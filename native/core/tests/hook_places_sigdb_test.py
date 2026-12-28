#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Does the game jump into the bytes a Kiln hook replaces? Every place sigdb names, on the server and client executables.

A hook replaces whole instructions: at least 5 bytes, and at least 14 where no memory is free within 2 GB. A jump of the game to
an instruction in the middle of them would run half a hook. For each place in the game's code this finds, by decoding the
function around it, the jumps and calls that land there and the switch tables that lead there:
  - inside the 5-byte hook: the test fails, unless NOT_HOOKED says why Kiln never hooks that place;
  - only inside the 14-byte one: listed. "kiln.hooks refuses it": hooks_chain.cpp looks for the same when it would write the
    long jump. "safetyhook refuses it": an instruction there cannot be moved that far. Anything else fails the test.

--measured DIR takes the newest server and client in DIR (server-*/enshrouded_server.exe, client-*/enshrouded.exe).

Static input files only; never launches or modifies an executable.
"""
import argparse
from concurrent.futures import ProcessPoolExecutor
from pathlib import Path
import sys

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "tools/sigport"))
import sides  # noqa: E402

SHORT, LONG = 5, 14
# Places Kiln hooks that have no name of their own: the call in front of a named one (kCallLen in ui_values_sources.cpp).
BESIDE = {"ui/GemForgeAffordSlot": -5, "ui/GemForgeAffordUpgrade": -5}
# The game jumps into the first instructions of these. Nothing hooks them; a new hook on one has to move.
RETURNS = "a return address, only compared"
NOT_HOOKED = {
    "chatui/HudLineReturn": RETURNS,
    "chatui/SocialLineReturn": RETURNS,
    "client/ActionbarSwapId": "only a landmark in sigdb; the hook is on client/ActionbarPageQuery",
    "gamedata/BuffLockHit": RETURNS,
    "gather/BreakableDone": "where the game resumes after the broken object gives its loot",
    "gather/PieceNext": "where the game resumes after a broken piece gives its material",
    "gather/RegrowNext": "where the game resumes after fruit grows back",
    "items/WeaponWearReturn": RETURNS,
    "preview/AttrInterp": "a byte inside an instruction, only read",
    "rules/RecipePaid": RETURNS,
    "set/CombatXp.level": "only read",
    "set/CombatXp.ret": "only read",
    "stations/client.AvailableListRet": RETURNS,
    "stations/client.AvailableRowRet1": RETURNS,
    "stations/client.AvailableRowRet2": RETURNS,
}


class Functions:
    """The exception table: which function a piece of code belongs to, its chained parts included."""

    def __init__(self, image):
        import numpy as np

        va, size = image.sections[".pdata"]
        table = np.frombuffer(image.img[va:va + size // 12 * 12], dtype="<u4").reshape(-1, 3)
        table = table[(table[:, 0] > 0) & (table[:, 1] > table[:, 0])]
        table = table[np.argsort(table[:, 0], kind="stable")]
        self.img = image.img
        self.begin, self.end, self.unwind = (table[:, i].tolist() for i in range(3))
        self.text = (image.text_va, image.text_va + len(image.text))

    def part(self, rva):
        """(begin, end, primary, in the table) of the entry around rva, or of the gap between two entries."""
        from bisect import bisect_right

        i = bisect_right(self.begin, rva) - 1
        if i >= 0 and rva < self.end[i]:
            return self.begin[i], self.end[i], self.primary(i), True
        begin = self.end[i] if i >= 0 else self.text[0]
        end = self.begin[i + 1] if i + 1 < len(self.begin) else self.text[1]
        return begin, end, begin, False

    def primary(self, i):
        begin, unwind = self.begin[i], self.unwind[i]
        for _ in range(32):
            if unwind & 1:  # it names another entry
                at = unwind & ~1
            elif (self.img[unwind] >> 3) & 4:  # UNW_FLAG_CHAININFO: the entry stands behind the unwind codes
                at = unwind + 4 + (self.img[unwind + 2] + 1 & ~1) * 2
            else:
                break
            begin, unwind = (int.from_bytes(self.img[at + k:at + k + 4], "little") for k in (0, 8))
        return begin


def candidates(image, wanted):
    """(from, to) of every byte in .text that reads as a relative jump or call to a wanted RVA, and of every aligned word that
    holds one. Bytes only: the caller decodes."""
    import numpy as np

    lo, step = image.text_va, 1 << 22
    size, code = len(image.text), np.frombuffer(image.text + bytes(8), dtype=np.uint8)
    jumps, words = [], []
    for start in range(0, size, step):
        n = min(step, size - start)
        b, second = code[start:start + n], code[start + 1:start + 1 + n]
        kinds = (
            ((b & 0xF0) == 0x70) | (b == 0xEB) | ((b & 0xFC) == 0xE0), 1, "i1",
        ), (
            (b == 0xE8) | (b == 0xE9), 1, "<i4",
        ), (
            (b == 0x0F) & ((second & 0xF0) == 0x80), 2, "<i4",
        )
        for mask, skip, kind in kinds:
            at = np.flatnonzero(mask) + start
            width = np.dtype(kind).itemsize
            value = code[at[:, None] + skip + np.arange(width)].copy().view(kind)[:, 0].astype(np.int64)
            to = at + lo + skip + width + value
            hit = np.isin(to, wanted)
            jumps += zip((at[hit] + lo).tolist(), to[hit].tolist())
    first = -lo & 3
    values = np.frombuffer(image.text[first:first + (size - first) // 4 * 4], dtype="<u4")
    hit = np.flatnonzero(np.isin(values, wanted))
    words = list(zip((hit * 4 + first + lo).tolist(), values[hit].tolist()))
    return jumps, words


def check_exe(side, path):
    import capstone
    from capstone import x86
    import numpy as np
    from peimg import Image
    from sigdb_check import Resolver

    image = Image(path)
    functions = Functions(image)
    text = functions.text
    symbols, _, _ = Resolver(image, sides.merged(ROOT / f"sigdb/symbols/{side}.json")).run()
    places = {name: s["rva"] for name, s in symbols.items() if s["ok"] and text[0] <= s.get("rva", 0) < text[1]}
    for name, offset in BESIDE.items():
        if name in places:
            places[f"{name} {offset}"] = places[name] + offset

    decoder = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)
    decoder.detail = True
    into = {}  # an instruction's RVA -> the places that replace it, though it is not their first
    replaced = {}  # name -> (bytes of the short hook, of the long one, the long one can be made)
    for name, at in places.items():
        size, short, movable, inner = 0, 0, True, []
        for ins in decoder.disasm(image.img[at:at + 48], at):
            if size:
                inner.append(at + size)
            if size < LONG:
                movable &= not ins.group(x86.X86_GRP_BRANCH_RELATIVE)
                movable &= all(o.type != x86.X86_OP_MEM or o.mem.base != x86.X86_REG_RIP for o in ins.operands)
            size += ins.size
            short = short or (size if size >= SHORT else 0)
            if size >= LONG:
                break
        if not short:
            continue  # data in the code section, never a hook
        replaced[name] = short, size, movable
        for rva in inner:
            into.setdefault(rva, []).append(name)

    plain = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)
    decoded = {}

    def lands(at, to):
        """Is there really a jump or call at `at`? Decoded from the start of its part, like the game's processor gets there."""
        begin, end, _, _ = functions.part(at)
        if begin not in decoded:
            jumps, here = {}, begin
            while here < end:
                for rva, size, mnemonic, operand in plain.disasm_lite(image.img[here:end], here):
                    here = rva + size
                    if operand.startswith("0x") and (mnemonic[0] == "j" or mnemonic.split()[-1][0] == "j" or "call" in mnemonic or
                                                     "loop" in mnemonic):
                        jumps[here] = int(operand, 16)
                else:
                    here += 1  # data between the instructions
            decoded[begin] = jumps
        size = {0x0F: 6, 0xE8: 5, 0xE9: 5}.get(image.img[at], 2)
        return decoded[begin].get(at + size) == to

    jumps, words = candidates(image, np.array(sorted(into), dtype=np.int64))
    hits = {}  # name -> [(offset, text, kiln.hooks sees it)]
    for kind, found in (("jump", jumps), ("table", words)):
        for at, to in found:
            begin, _, primary, in_table = functions.part(at)
            for name in into[to]:
                place = places[name]
                if place <= at < place + replaced[name][1]:
                    continue
                _, _, own, _ = functions.part(place)
                if kind == "table":
                    # a table stands in its own function, or right behind it; the same number elsewhere is chance
                    if primary != own and (in_table or functions.part(begin - 1)[2] != own):
                        continue
                elif not lands(at, to):
                    continue
                hits.setdefault(name, []).append((to - place, f"{at:#x} {'jumps' if kind == 'jump' else 'leads'} to +{to - place}",
                                                  primary == own))

    lines, bad = [], 0
    for name in sorted(hits):
        short, size, movable = replaced[name]
        inside = [h for h in hits[name] if h[0] < short]
        where = f"{name} at {places[name]:#x}"
        if inside:
            why = NOT_HOOKED.get(name)
            bad += not why
            lines.append(f"  {'not hooked' if why else 'FAIL'}: {where}, {short} bytes: {', '.join(h[1] for h in inside[:4])}" +
                         (f" ({why})" if why else ""))
            continue
        if not movable:
            verdict = "safetyhook refuses it"
        elif any(h[2] for h in hits[name]):
            verdict = "kiln.hooks refuses it"
        else:
            verdict = "FAIL: nothing refuses it, the jump is in another function"
            bad += 1
        lines.append(f"  long only: {where}, {size} bytes: {', '.join(h[1] for h in hits[name][:4])} ({verdict})")
    left_out = sorted(name for name, s in symbols.items() if not s["ok"])
    head = f"{'FAIL' if bad else 'ok'} {side} {Path(path).parent.name}: {len(replaced)} places, {bad} bad" + (
        f", not found here: {', '.join(left_out)}" if left_out else "")
    return bad, "\n".join([head, *lines])


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--server", type=Path, action="append", default=[])
    ap.add_argument("--client", type=Path, action="append", default=[])
    ap.add_argument("--measured", type=Path, metavar="DIR")
    args = ap.parse_args()
    known = set().union(*(sides.merged(ROOT / f"sigdb/symbols/{side}.json")["symbols"] for side in ("server", "client")))
    gone = sorted((set(NOT_HOOKED) | set(BESIDE)) - known)
    if gone:
        print(f"FAIL: named in this test, not in sigdb: {', '.join(gone)}")
        return 1
    print(f"ok: the {len(NOT_HOOKED) + len(BESIDE)} places this test names are in sigdb")
    if args.measured:
        args.server += sorted(args.measured.glob("server-*/enshrouded_server.exe"))[-1:]
        args.client += sorted(args.measured.glob("client-*/enshrouded.exe"))[-1:]
        if not args.server or not args.client:
            ap.error(f"--measured: no server and client builds in {args.measured}")
    exes = [("server", p) for p in args.server] + [("client", p) for p in args.client]
    if not exes:
        print("SKIP hook places in the game's code: supply --server and/or --client static exe copies")
        return 0
    bad = 0
    with ProcessPoolExecutor(max_workers=4) as pool:
        for wrong, text in pool.map(check_exe, *zip(*exes)):
            bad += wrong
            print(text, flush=True)
    return 1 if bad else 0


if __name__ == "__main__":
    raise SystemExit(main())
