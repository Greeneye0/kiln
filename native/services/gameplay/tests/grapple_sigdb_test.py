#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""kiln-gameplay's grapple link (grapple.cpp) on read-only copies of the game executables.

    python3 -I native/services/gameplay/tests/grapple_sigdb_test.py [--server <enshrouded_server.exe>] \
        [--client <enshrouded.exe>] ...

With no executable given it checks the pinned pair from the runners' read-only cache (server 27410843, client
27410447; `tools/run exec --need game-exes`). On every exe: sigdb/symbols/server.d/grapple.json resolves (the client
composes the same file); gameplay/GrapplePullSite is a call of gameplay/GrapplePullCheck inside gameplay/GrappleSelect,
followed by `test al, al; je`; between the candidate loop's id loads and the site nothing writes edi or r13 except the
loads themselves and nothing jumps into that stretch from outside it; rbp is set once by the prologue and the program
context's home slot [rbp + gameplay/grapple.ctx] is never written in the body; and the predicate's table, evaluated
from its instructions for every type and both facts, is the one grapple.cpp relies on: type 1 answers true and type 0
false whatever the facts (the link's accept and reject), type 2 (PullTarget) asks one of two skills by the
flying-enemy fact. Requires Capstone. No executable is launched or modified.
"""
import argparse
from pathlib import Path
import struct
import sys

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools" / "sigport"))
sys.path.insert(0, str(ROOT / "tools" / "typegen"))
import catalog  # noqa: E402
from capstone import Cs, CS_ARCH_X86, CS_MODE_64  # noqa: E402
from peimg import Image  # noqa: E402
from sides import compose  # noqa: E402
from sigdb_check import Resolver  # noqa: E402

CACHE = Path("/mnt/Dongus/kiln-wave/sfi/out/binaries")
PINNED = (("server", CACHE / "server-27410843" / "enshrouded_server.exe"),
          ("client", CACHE / "client-27410447" / "enshrouded.exe"))
SELECT, CHECK, SITE = "gameplay/GrappleSelect", "gameplay/GrapplePullCheck", "gameplay/GrapplePullSite"
SELECT_SIZE = 0x1498  # the selector's body on 27235125 / 27234833 (its .pdata chunks end there)
TYPES = {1: "PullToggleEntity", 2: "PullTarget", 3: "PullSelf", 4: "SwingSelf", 5: "Auto"}
EDI = {"edi", "rdi", "di", "dil"}
R13 = {"r13", "r13d", "r13w", "r13b"}
RBP = {"rbp", "ebp", "bp", "bpl"}
failures = 0
passes = 0


def check(ok, message):
    global failures, passes
    if ok:
        passes += 1
        print("PASS " + message, flush=True)
    else:
        failures += 1
        print("FAIL " + message, flush=True)
    return ok


def resolve(side, image):
    doc = {"symbols": {}, "constants": {}, "features": {}}
    for _, part, _ in compose(side):
        for k in doc:
            doc[k].update(part.get(k, {}))
    syms, consts, feats = Resolver(image, doc).run()
    return syms, consts, feats


def writes(i, regs):
    """i writes one of regs as its destination (a store into the first operand)."""
    if i.mnemonic in ("cmp", "test", "push", "bt", "call", "ret", "nop") or i.mnemonic.startswith("j"):
        return False
    if i.mnemonic.startswith("cmov") or i.mnemonic.startswith("set") or i.mnemonic in (
            "mov", "movzx", "movsx", "movsxd", "lea", "xor", "or", "and", "add", "sub", "inc", "dec", "imul", "shl",
            "shr", "sar", "pop", "xchg", "neg", "not", "bts", "btr", "movd", "movq", "cvttss2si", "cvttsd2si"):
        return i.op_str.split(",")[0].strip() in regs
    return False


def evaluate(insns, by_addr, entry, end, kind, has_a, has_ab):
    """The predicate's answer for (r8b = kind, r9b = has_a, [rsp + 0x28] = has_ab): True, False or ("skill", slot)."""
    r10, zf, ecx_slot, pc, al = 0, False, None, entry, 0
    for _ in range(64):
        i = by_addr.get(pc)
        if i is None:
            return ("lost", pc)
        m, ops = i.mnemonic, i.op_str
        nxt = i.address + i.size
        if m == "movzx" and ops == "r10d, r8b":
            r10 = kind
        elif m == "sub" and ops == "r10d, 1":
            r10 = (r10 - 1) & 0xFFFFFFFF
            zf = r10 == 0
        elif m == "cmp" and ops == "r10d, 1":
            zf = r10 == 1
        elif m == "test" and ops == "r9b, r9b":
            zf = not has_a
        elif m == "cmp" and ops == "byte ptr [rsp + 0x28], 0":
            zf = not has_ab
        elif m == "xor" and ops == "al, al":
            al = 0
        elif m == "mov" and ops == "al, 1":
            al = 1
        elif m == "mov" and ops == "r8, rcx":
            pass
        elif m == "mov" and ops.startswith("ecx, dword ptr [rip + "):
            ecx_slot = nxt + int(ops.split("+ ")[1].rstrip("]"), 16)
        elif m == "ret":
            return bool(al)
        elif m in ("je", "jmp"):
            target = int(ops, 16)
            if m == "jmp" and not (entry <= target < end):
                return ("skill", ecx_slot)
            if m == "jmp" or zf:
                pc = target
                continue
        else:
            return ("unknown", f"{m} {ops}")
        pc = nxt
    return ("loop", pc)


def side_check(label, side, path):
    image = Image(Path(path))
    syms, consts, feats = resolve(side, image)
    if not check(feats.get("gameplay.grapple_pull_check") is True, f"{label}: feature gameplay.grapple_pull_check resolves"):
        for n in (SELECT, CHECK, SITE, "@gameplay/GrappleSelect.ids"):
            print(f"     {n}: {syms.get(n)}")
        return
    entry, pred, site = (syms[n]["rva"] for n in (SELECT, CHECK, SITE))
    ctx = consts["gameplay/grapple.ctx"]["value"]
    print(f"     GrappleSelect {entry:#x}, site +{site - entry:#x}, GrapplePullCheck {pred:#x}, ctx [rbp + {ctx:#x}]")
    md = Cs(CS_ARCH_X86, CS_MODE_64)
    body = list(md.disasm(bytes(image.img[entry:entry + SELECT_SIZE]), entry))
    by_addr = {i.address: i for i in body}
    check(site in by_addr, f"{label}: the site is on an instruction boundary of the selector")
    s = by_addr.get(site)
    if s is None:
        return
    after = by_addr.get(site + 5)
    check(s.mnemonic == "call" and int(s.op_str, 16) == pred, f"{label}: the site calls gameplay/GrapplePullCheck")
    check(after is not None and after.mnemonic == "test" and after.op_str == "al, al" and
          by_addr.get(site + 7) is not None and by_addr[site + 7].mnemonic == "je",
          f"{label}: test al, al; je <next candidate> follows the site")
    upto = [i for i in body if i.address < site]

    # rbp: the prologue's lea only; the context's home slot never written after the prologue
    rbp_writes = [i for i in upto if writes(i, RBP)]
    check(len(rbp_writes) == 1 and rbp_writes[0].mnemonic == "lea" and rbp_writes[0].op_str == "rbp, [rax - 0x878]",
          f"{label}: rbp is set once, by the prologue (entry rsp - 0x878)")
    check(ctx == 0x878 + 0x18, f"{label}: [rbp + {ctx:#x}] is the selector's r8 home slot")
    home = f"[rbp + {ctx:#x}]"
    check(not any(i.op_str.split(",")[0].strip().endswith(home) for i in upto if i.mnemonic.startswith("mov")),
          f"{label}: nothing stores into the context's home slot before the site")

    # edi = the candidate, r13d = its root, from their loads to the site
    load = next((i for i in upto if i.mnemonic == "mov" and i.op_str == "edi, dword ptr [rsi + rbx*8]"), None)
    root = next((i for i in upto if i.mnemonic == "mov" and i.op_str == "r13d, eax"), None)
    if not check(load is not None and root is not None and load.address < root.address,
                 f"{label}: the candidate's id load and the root's move come before the site"):
        return
    stretch = [i for i in upto if i.address > load.address]
    check(not any(writes(i, EDI) for i in stretch), f"{label}: nothing writes edi between the candidate's load and the site")
    r13 = [i for i in upto if i.address > root.address and writes(i, R13)]
    check(len(r13) == 1 and r13[0].op_str == "r13d, dword ptr [rsi + rbx*8]",
          f"{label}: r13d changes only to the candidate's own id (no root) between the root's move and the site")
    inside = set(i.address for i in stretch)
    entering = []
    for i in body:
        if (i.mnemonic.startswith("j") or i.mnemonic == "call") and i.op_str.startswith("0x"):
            t = int(i.op_str, 16)
            if t in inside and t != load.address and i.address not in inside and i.address != load.address:
                entering.append(f"{i.address:#x}->{t:#x}")
    check(not entering, f"{label}: no branch enters the stretch from outside it ({', '.join(entering) or 'none'})")

    # The updater uses the very same accessor for currentEntityId and for the selector's third argument.
    # Check both call sites, rather than inferring what that home slot holds from the selector alone.
    # Server 27410843 moved this function. Follow the registered descriptor,
    # as the program catalog does, so the first instruction really is its entry.
    updates = set()
    for registration, _ in catalog.registrations(image, syms["world/RegisterProgram"]["rva"]):
        descriptor = catalog.descriptor_at(image, registration)
        if descriptor is None:
            continue
        program = catalog.read_descriptor(image, descriptor)
        if program["name"] == "player_update_hookshot_targeting" and program["update"]:
            updates.add(struct.unpack_from("<Q", image.img, descriptor + 0x10)[0] - image.base)
    if not check(len(updates) == 1, f"{label}: one registered player_update_hookshot_targeting update"):
        return
    update, = updates
    caller = list(md.disasm(bytes(image.img[update:update + 0x510]), update))
    current = syms["world/CurrentEntityId"]["rva"]
    calls = {int(i.op_str, 16): n for n, i in enumerate(caller)
             if i.mnemonic == "call" and i.op_str.startswith("0x")}
    player, select = calls.get(current, -1), calls.get(entry, -1)
    check(5 < player < select and caller[player - 5].op_str == "rcx, r14" and
          caller[select - 10].op_str == "r8, r14" and
          [i.op_str for i in caller[:select] if writes(i, {"r14", "r14d", "r14w", "r14b"})] == ["r14, rcx"],
          f"{label}: the updater passes its currentEntityId accessor to the selector")
    check(by_addr[site + 13].op_str == "r8, qword ptr [r14 + 0x140]" and by_addr[site + 13].mnemonic == "mov",
          f"{label}: the accepted path overwrites r8 immediately after the branch")
    skip = int(by_addr[site + 7].op_str, 16)
    advance = [i for i in body if skip <= i.address <= skip + 0x22]
    check(len(advance) == 8 and advance[3].mnemonic == "inc" and advance[3].op_str == "ax" and
          advance[-1].mnemonic == "jb" and int(advance[-1].op_str, 16) <= load.address and
          all("r8" not in i.op_str for i in advance),
          f"{label}: the rejected path advances to the next candidate without using r8")

    # the predicate's table
    pins = list(md.disasm(bytes(image.img[pred:pred + 0x5b]), pred))
    pby = {i.address: i for i in pins}
    end = pred + 0x5b
    table = {}
    for kind in range(0, 256):
        for a in (0, 1):
            for ab in (0, 1):
                if ab and not a:
                    continue  # the selector passes has_ab = has_a && second: never (0, 1)
                table[(kind, a, ab)] = evaluate(pins, pby, pred, end, kind, a, ab)
    bad = [k for k, v in table.items() if isinstance(v, tuple) and v[0] != "skill"]
    check(not bad, f"{label}: the predicate evaluates for every type and fact ({bad[:3]})")
    check(all(table[(1, a, ab)] is True for a, ab in ((0, 0), (1, 0), (1, 1))),
          f"{label}: type 1 ({TYPES[1]}) answers true whatever the facts (the link's accept)")
    check(all(table[(0, a, ab)] is False for a, ab in ((0, 0), (1, 0), (1, 1))),
          f"{label}: type 0 (None) answers false whatever the facts (the link's reject)")
    check(all(table[(k, a, ab)] is False for k in range(6, 256) for a, ab in ((0, 0), (1, 0), (1, 1))),
          f"{label}: types 6..255 answer false")
    check(all(table[(k, a, ab)] is True for k in (4, 5) for a, ab in ((0, 0), (1, 0), (1, 1))),
          f"{label}: {TYPES[4]} and {TYPES[5]} answer true")
    pt = [table[(2, a, ab)] for a, ab in ((0, 0), (1, 0), (1, 1))]
    check(all(isinstance(v, tuple) and v[0] == "skill" for v in pt) and pt[0] == pt[1] and pt[1] != pt[2],
          f"{label}: {TYPES[2]} asks a skill: one for a flying enemy, another otherwise, the first fact alone changes nothing")
    ps = [table[(3, a, ab)] for a, ab in ((0, 0), (1, 0), (1, 1))]
    check(ps[0] is True and isinstance(ps[1], tuple) and ps[1] == ps[2],
          f"{label}: {TYPES[3]} answers true without the first fact, else asks a skill")


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--if-cached", action="store_true", help="skip the default pair when the cache is absent")
    ap.add_argument("--server", action="append", default=[])
    ap.add_argument("--client", action="append", default=[])
    args = ap.parse_args()
    runs = [("server", p) for p in args.server] + [("client", p) for p in args.client]
    if not runs:
        runs = [(s, p) for s, p in PINNED]
        missing = [str(p) for _, p in runs if not p.is_file()]
        if len(missing) == len(runs) and args.if_cached:
            print("SKIP grapple_sigdb_test.py: no pinned pair in the read-only cache (run with --need game-exes)")
            return 0
        if missing:
            print("FAIL the pinned executables are not in the read-only cache (run with --need game-exes): " +
                  ", ".join(missing))
            return 1
    for side, path in runs:
        side_check(f"{side} {Path(path).parent.name}/{Path(path).name}", side, path)
    print(f"{passes} passed, {failures} failed", flush=True)
    return 1 if failures or not passes else 0


if __name__ == "__main__":
    sys.exit(main())
