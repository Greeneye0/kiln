#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Read-only test of the tools impact binding's entry on explicitly supplied game copies. Never executes a binary.

kiln.tools detours gameplay/TerraformImpact at its entry and calls on with copied arguments (impact_binding.cpp). Each
build is identified by its sha256 (a build record in sigdb/builds) and checked from its own code:

- sigdb resolves the symbol where the build record says, at a function start (.pdata);
- its first bytes have the shape impact_entry.h qualifies: rcx and r8 homed, rbp, rbx, rsi pushed, then three of r12..r15
  in order, followed by lea rbp,[rsp+disp32] (no fourth push); no other .pdata entry matches it. Which three is the
  compiler's register choice (r13 r14 r15 on server 26430253 and client 26430625, r12 r13
  r15 on server 27054986); the binding reads no callee-saved register, so the shape leaves it free;
- those bytes are impact_dispatch_test.cpp's fixture for that build (the host test installs the binding with them);
- the native ABI the binding copies: out in rcx and returned, args in rdx (ArgSlice: its data qword, the nine handles read
  as dwords +0..+0x20 and no more), ctx in r8 (layout at +0, instance data at +0x10, iterator context at +0x30);
- the game's own missing-argument result, which the binding's refusal writes: {u8 0x18 @0, u32 0 @4, u8 0 @8};
- the tool hooks run synchronously under it: the carve dispatch and kernel, building removal, history, the cost builder
  and scale and the material list append are reached from it by direct calls (no job handoff), so the binding's
  thread-local policy scope covers them.

    python3 -I native/services/tools/tests/impact_entry_sigdb_test.py --server <server exe> --client <client exe> \
        [--server-27054986 <server 27054986 exe>]
"""
import argparse
import collections
import hashlib
import json
from pathlib import Path
import re
import struct
import sys

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/sigport"))
from peimg import Image  # noqa: E402
from sides import compose  # noqa: E402
from sigdb_check import Resolver  # noqa: E402
from capstone import Cs, CS_ARCH_X86, CS_MODE_64  # noqa: E402

SYMBOL = "gameplay/TerraformImpact"
HOOKED = ["tools/TerrainCarveDispatch", "tools/TerrainCarveKernel", "tools/RemoveBuildingVoxels", "tools/HistoryBegin",
          "tools/TerrainCostBuild", "tools/TerrainCostScale", "tools/MaterialListAppend"]
TOOLS = ROOT / "native/services/tools"
passed = failed = 0


def check(ok, message):
    global passed, failed
    if ok:
        passed += 1
        print("PASS " + message, flush=True)
    else:
        failed += 1
        print("FAIL " + message, flush=True)
    return ok


def entry_rule():
    """impact_entry.h's qualified shape: the literal prefix and the number of callee-saved pushes after it."""
    path = TOOLS / "impact_entry.h"
    if not path.is_file():
        return None
    text = path.read_text()
    prefix = re.search(r"impact_entry_prefix\[\]\s*=\s*\{([^}]*)\}", text)
    saves = re.search(r"impact_entry_saves\s*=\s*(\d+)", text)
    suffix = re.search(r"impact_entry_suffix\[\]\s*=\s*\{([^}]*)\}", text)
    if not prefix or not saves or not suffix:
        return None
    return (bytes(int(x, 16) for x in prefix.group(1).split(",")), int(saves.group(1)),
            bytes(int(x, 16) for x in suffix.group(1).split(",")))


def qualifies(entry, rule):
    """The C++ rule: the prefix, `saves` ascending pushes 41 54..41 57, then the frame instruction's fixed bytes."""
    prefix, saves, suffix = rule
    end = len(prefix) + 2 * saves
    if len(entry) != end + len(suffix) or entry[:len(prefix)] != prefix or entry[end:] != suffix:
        return False
    last = 0x53
    for i in range(len(prefix), end, 2):
        if entry[i] != 0x41 or not last < entry[i + 1] <= 0x57:
            return False
        last = entry[i + 1]
    return True


def fixtures():
    text = (TOOLS / "tests/impact_dispatch_test.cpp").read_text()
    return {(m.group(1), int(m.group(2))): bytes(int(x, 16) for x in m.group(3).split(","))
            for m in re.finditer(r"entry_(server|client)_(\d+)\[\]\s*=\s*\{([^}]*)\}", text)}


class Functions:
    """.pdata functions, chained unwind ranges folded into their primary."""

    def __init__(self, image):
        self.image = image
        va, size = image.sections[".pdata"]
        rows = {}
        for off in range(va, va + size, 12):
            begin, end, unwind = struct.unpack_from("<III", image.img, off)
            if begin == 0:
                break
            rows[begin] = (end, unwind)
        self.chunks = collections.defaultdict(list)
        for begin, (end, _) in rows.items():
            self.chunks[self.primary(rows, begin)].append((begin, end))
        self.md = Cs(CS_ARCH_X86, CS_MODE_64)

    def primary(self, rows, begin):
        for _ in range(64):
            unwind = rows[begin][1]
            if unwind & 1:  # an indirect entry names another RUNTIME_FUNCTION
                begin = struct.unpack_from("<I", self.image.img, unwind & ~1)[0]
                continue
            flags, count = self.image.img[unwind] >> 3, self.image.img[unwind + 2]
            if not flags & 4:  # UNW_FLAG_CHAININFO
                return begin
            begin = struct.unpack_from("<I", self.image.img, unwind + 4 + ((count + 1) & ~1) * 2)[0]
        return begin

    def code(self, f):
        for begin, end in sorted(self.chunks.get(f, [])):
            yield from self.md.disasm(self.image.img[begin:end], begin)

    def callees(self, f):
        for i in self.code(f):
            if i.mnemonic in ("call", "jmp") and i.op_str.startswith("0x"):
                target = int(i.op_str, 16)
                if i.mnemonic == "call" or (target in self.chunks and target != f):  # a jmp to a function: a tail call
                    yield target

    def reached(self, root, depth):
        seen, frontier = {root}, [root]
        for _ in range(depth):
            frontier = [t for f in frontier for t in self.callees(f) if not (t in seen or seen.add(t))]
        return seen


MEM = re.compile(r"(?:byte|word|dword|qword) ptr \[(\w+)(?: \+ (0x[0-9a-f]+|\d+))?\]$")
LOW = {"eax": "rax", "ebx": "rbx", "ecx": "rcx", "edx": "rdx", "esi": "rsi", "edi": "rdi", "ebp": "rbp", "esp": "rsp",
       "ax": "rax", "bx": "rbx", "cx": "rcx", "dx": "rdx", "si": "rsi", "di": "rdi", "al": "rax", "bl": "rbx", "cl": "rcx",
       "dl": "rdx", "sil": "rsi", "dil": "rdi"}


def mem(op):
    """(base register, displacement) of a plain [reg + disp] operand, else None."""
    m = MEM.match(op.strip())
    return (m.group(1), int(m.group(2), 0) if m.group(2) else 0) if m else None


def reg64(name):
    """The 64-bit register a register operand writes (r8d -> r8, eax -> rax); a memory operand as it is."""
    return LOW.get(name, re.sub(r"^(r\d+)[dwb]$", r"\1", name))


def operands(i):
    return [o.strip() for o in i.op_str.split(",", 1)] if i.op_str else []


def abi(functions, rva, side):
    """The entry block (up to the first call after the stack probe): which registers hold out, ctx, the args and their
    data while the argument handles are read, and what is read through them."""
    out, ctx, args, data = {"rcx"}, {"r8"}, {"rdx"}, set()
    handles, ctx_reads, homes = set(), set(), []
    calls = 0
    for i in functions.code(rva):
        ops = operands(i)
        if i.mnemonic == "call":
            calls += 1
            if calls == 2:
                break
            continue
        if len(ops) != 2:
            continue
        dst, src = ops
        m = mem(src)
        if i.mnemonic == "mov" and len(homes) < 2 and mem(dst) and mem(dst)[0] == "rsp":
            homes.append((mem(dst)[1], src))
            continue
        # what the source names, before the destination is overwritten (mov rdx, [rdx] reads the args, then holds data)
        copies = [alias for alias in (out, ctx) if i.mnemonic == "mov" and src in alias]
        if m and m[0] in ctx:
            ctx_reads.add(m[1])
        loads_data = i.mnemonic == "mov" and m is not None and m[0] in args and m[1] == 0 and src.startswith("qword")
        if m and m[0] in data and src.startswith("dword") and i.mnemonic in ("mov", "movzx"):
            handles.add(m[1])
        if i.mnemonic in ("cmp", "test", "bt"):  # they write no operand
            continue
        target = reg64(dst)
        for alias in (out, ctx, args, data):
            alias.discard(target)
        for alias in copies:
            alias.add(target)
        if loads_data:
            data.add(target)
    check(homes == [(0x18, "r8"), (8, "rcx")], f"{side}: the entry homes ctx (r8) at [rsp+0x18] and out (rcx) at [rsp+8]: {homes}")
    check({0, 0x10, 0x30} <= ctx_reads, f"{side}: ctx's layout (+0), instance data (+0x10) and iterator context (+0x30) are read: "
          f"{sorted(hex(x) for x in ctx_reads)}")
    check(sorted(handles) == [4 * k for k in range(9)] and not data,
          f"{side}: the nine argument handles are read, +0..+0x20, the last over the data pointer: {[hex(o) for o in sorted(handles)]}")
    check(out - {"rcx"} != set(), f"{side}: out is kept in {sorted(out)}")
    return out


def refusal_shape(functions, rva, out, side):
    """The game's own missing-argument exit: 0x18 @0, a zero dword @4, 0 @8 written to out; out is what it returns."""
    code = list(functions.code(rva))
    found = returns = False
    for k, i in enumerate(code):
        ops = operands(i)
        if i.mnemonic == "mov" and len(ops) == 2 and ops[0] == "rax" and ops[1] in out:
            returns = True
        if not (i.mnemonic == "mov" and len(ops) == 2 and ops[1] == "0x18" and ops[0].startswith("byte ptr")):
            continue
        m = mem(ops[0])
        if not m or m[1] != 0 or m[0] not in out:
            continue
        window = code[max(0, k - 4):k]
        zero = {operands(w)[0] for w in window if w.mnemonic == "xor" and len(set(operands(w))) == 1} | {"0"}
        dword4 = any(w.mnemonic == "mov" and operands(w)[0].startswith("dword") and mem(operands(w)[0]) == (m[0], 4)
                     and operands(w)[1] in zero for w in window)
        byte8 = any(w.mnemonic == "mov" and operands(w)[0].startswith("byte") and mem(operands(w)[0]) == (m[0], 8)
                    and operands(w)[1] == "0" for w in window)
        found = found or (dword4 and byte8)
    check(found, f"{side}: the missing-argument exit writes {{0x18, 0, 0}} to the impact's result")
    check(returns, f"{side}: the impact returns its result (rax = out)")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", required=True)
    parser.add_argument("--client", required=True)
    parser.add_argument("--server-27054986", dest="server_27054986", help="the server 27054986 exe (d6037fd6), read as data")
    parser.add_argument("--server-27410843", dest="server_27410843", help="the server 27410843 exe (8fbc801b), read as data")
    parser.add_argument("--client-27410447", dest="client_27410447", help="the client 27410447 exe (189a2b13), read as data")
    args = parser.parse_args()
    rule = entry_rule()
    check(rule is not None, "impact_entry.h declares the binding's qualified entry (impact_entry_prefix, impact_entry_saves)")
    known = fixtures()
    for side, path in [
        ("server", args.server),
        ("client", args.client),
        ("server", args.server_27054986),
        ("server", args.server_27410843),
        ("client", args.client_27410447),
    ]:
        if path is None:
            continue
        sha = hashlib.sha256(Path(path).read_bytes()).hexdigest()
        record_path = ROOT / f"sigdb/builds/{side}/{sha}.json"
        if not check(record_path.is_file(), f"{side} {sha[:8]}: a build record"):
            continue
        record = json.loads(record_path.read_text())
        build = record["steam_build"]
        label = f"{side} {build}"
        image = Image(path)
        doc = {"symbols": {}, "constants": {}}
        for _, part, _ in compose(side):
            doc["symbols"].update(part.get("symbols", {}))
        resolver = Resolver(image, doc)
        resolver.resolve(SYMBOL)
        rva = resolver.symbols[SYMBOL].get("rva")
        if not check(rva is not None and f"{rva:#x}" == record["symbols"].get(SYMBOL),
                     f"{label}: sigdb resolves {SYMBOL} at the record's {record['symbols'].get(SYMBOL)} ({resolver.symbols[SYMBOL]})"):
            continue
        functions = Functions(image)
        check(rva in functions.chunks, f"{label}: {SYMBOL} {rva:#x} is a function start (.pdata)")
        size = len(rule[0]) + 2 * rule[1] + len(rule[2]) if rule else 19
        entry = image.img[rva:rva + size]
        check(rule is not None and qualifies(entry, rule), f"{label}: its entry {entry.hex(' ')} has the qualified shape")
        matches = [f for f in functions.chunks if rule and qualifies(image.img[f:f + size], rule)]
        check(matches == [rva], f"{label}: no other function entry has the qualified shape: {[hex(f) for f in matches]}")
        # the shape is no wildcard: a volatile register pushed, the saves out of order, another prefix byte all refuse
        for at, value, what in [(14, 0x50, "r8 pushed"), (16, entry[14], "a register pushed twice"), (12, 0x57, "rdi for rsi"),
                                (18, 0x58, "pop r8")]:
            changed = bytearray(entry)
            changed[at] = value
            check(rule is not None and not qualifies(bytes(changed), rule), f"{label}: its entry with {what} does not qualify")
        check(known.get((side, build)) == entry, f"{label}: impact_dispatch_test.cpp installs with this entry (entry_{side}_{build})")
        out = abi(functions, rva, label)
        refusal_shape(functions, rva, out, label)
        reached = functions.reached(rva, 6)
        for name in HOOKED:
            target = record["symbols"].get(name)
            check(target is not None and int(target, 16) in reached,
                  f"{label}: {name} {target} runs synchronously under {SYMBOL} (direct calls)")
    print(f"impact entry sigdb: {passed} passed, {failed} failed")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
