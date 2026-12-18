#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Static proofs of kiln.skills.purchase_burst (sigdb/symbols/client.d/skills-burst.json, feature skills.purchase_burst,
KR-G3ZC, 0.2.0-dev.33.17) on explicit read-only client exes; nothing is run and no file is changed.

    python3 -I native/services/skills/tests/purchase_burst_sigdb_test.py [client.exe ...]

Without arguments it takes KILN_CLIENT_EXE and the six pinned clients under /mnt/Dongus/kiln-wave/sfi/out/binaries
(26430625, 27054636, 27063612, 27093864, 27234833, 27410447) when available. Missing files are skipped. Per exe:
  1. Goose's 13 bytes (movss xmm1,[rdi+4]; movaps xmm6,xmm0; movss xmm0,[rdi+8]) occur once in .text, the fixed
     13 bytes (+0xc / +0x10) nowhere: the shipped exe draws the burst at the canvas-local position;
  2. the function holding them starts 0x39e bytes before them (.pdata): skills/TreePageDrawNode;
  3. on 27054636, 27063612, 27093864, 27234833 and 27410447 the composed client set resolves skills.purchase_burst,
     skills/TreePageBurst is the site, X / Y its displacement bytes (+4 / +12), every pattern of skills-burst.json
     matches once in DrawNode and once in .text, the constants are 4 / 8 / 0xc / 0x10, entry_canvas_x is
     skills/page.entry_screen_pos, and the qualification row is this exe's;
  4. in DrawNode, both screen-centre stores lie on every path from its entry to the burst (the burst is unreachable
     with either store removed), no path from them to the burst sets RDI or writes the entry's +0xc / +0x10
     again, and the functions called on that path with the entry or the page (DrawNodeVisual and two others)
     write no +0xc / +0x10 at all (the other calls there are handed neither);
  5. a detour on DrawNode (skills.page_overflow's) relocates at most 32 bytes from its entry; the site is 0x39e in;
  6. a copy with the fix already in place (Flameborn Skills first) still matches the same addresses; a copy whose
     13 bytes have another shape (movaps xmm6,xmm0 changed) matches nothing, so the feature stays off there;
  7. on 26430625 DrawNode does not resolve (skills/TreePageDrawNodes has another call shape there), so the feature
     stays off; its DrawNode, found from the site, has the same bug (4. and 5. hold there) and is 27410447's
     instructions but for two UI bundle offsets (+0x9c, +0x425), outside the site;
  8. DrawNode is the same instructions on every qualified build (relocations aside).
"""
import bisect
import copy
import hashlib
import os
import struct
import sys
from pathlib import Path

sys.dont_write_bytecode = True
HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[3]
sys.path.insert(0, str(ROOT / 'tools/sigport'))
sys.path.insert(0, str(HERE))
from peimg import Image  # noqa: E402
from sides import compose  # noqa: E402
from sigdb_check import Resolver, parse  # noqa: E402
from canvas_sigdb_test import fn_bounds, same_code  # noqa: E402

BIN = Path('/mnt/Dongus/kiln-wave/sfi/out/binaries')
KNOWN = {'5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77': 26430625,
         '9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c': 27054636,
         '20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d': 27063612,
         '12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33': 27093864,
         '598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6': 27234833,
         '189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478': 27410447}
QUALIFIED = (27054636, 27063612, 27093864, 27234833, 27410447)
MEASURED = 27410447                      # Goose's build: DrawNode 0x140ccdc70, site 0x140cce00e
GAME = bytes.fromhex('F30F104F04 0F28F0 F30F104708')
FIXED = bytes.fromhex('F30F104F0C 0F28F0 F30F104710')
SITE_AT = 0x39e                          # the site's offset in DrawNode on every build
STORES = (0x25a, 0x26b)                  # movss [rdi+0xc],xmm0 / movss [rdi+0x10],xmm0
DETOUR_MAX = 32                          # safetyhook's trampoline buffer (hooks_chain.cpp make_patch)
OTHER_BUNDLE = {0x9c, 0x425}             # where 26430625's DrawNode differs from 27410447's
checks = 0
SEEN = {}


def check(ok, text):
    global checks
    checks += 1
    if not ok:
        raise AssertionError(text)
    print('PASS ' + text, flush=True)


def matches(image, pattern, lo=None, hi=None):
    rx, _, _ = parse(pattern)
    lo = image.text_va if lo is None else lo
    hi = image.text_va + len(image.text) if hi is None else hi
    out, i = [], lo
    while True:
        m = rx.search(image.img, i, hi)
        if not m:
            return out
        out.append(m.start())
        i = m.start() + 1


def raw(image, data):
    out, i = [], 0
    while True:
        i = image.text.find(data, i)
        if i < 0:
            return out
        out.append(image.text_va + i)
        i += 1


def pdata(image):
    """.pdata rows (begin, end, unwind info), sorted."""
    va, size = image.sections['.pdata']
    rows = []
    for off in range(va, va + size, 12):
        b, e, u = struct.unpack_from('<III', image.img, off)
        if b == 0:
            break
        rows.append((b, e, u))
    rows.sort()
    return rows, [r[0] for r in rows]


def root(image, row):
    """The function a .pdata row belongs to: its unwind info's chain (UNW_FLAG_CHAININFO) to the first row."""
    while True:
        u = row[2]
        flags, codes = image.img[u] >> 3, image.img[u + 2]
        if not flags & 4:
            return row
        at = u + 4 + 2 * (codes + (codes & 1))
        row = struct.unpack_from('<III', image.img, at)


def function_of(image, table, rva):
    """(begin, end) of the function holding rva: its first row and the rows chained to it right after (a function
    whose unwind data the linker split, as 26430625's DrawNode at +0x11f)."""
    rows, starts = table
    i = bisect.bisect_right(starts, rva) - 1
    if i < 0 or not rows[i][0] <= rva < rows[i][1]:
        return None
    first = root(image, rows[i])
    j = bisect.bisect_left(starts, first[0])
    end = rows[j][1]
    while j + 1 < len(rows) and rows[j + 1][0] == end and root(image, rows[j + 1])[0] == first[0]:
        j += 1
        end = rows[j][1]
    return first[0], end


def leaf(image, rva):
    """(rva, end) of a function without unwind data (a leaf): to the int3 padding after it. Running on into the next
    function only adds instructions to check, so it can fail the test, never pass it wrongly."""
    for i in disasm(image, rva, rva + 0x1000):
        if i.mnemonic == 'int3':
            return rva, i.address
    return None


def disasm(image, lo, hi):
    import capstone
    md = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)
    md.detail = True
    return list(md.disasm(image.img[lo:hi], lo))


def resolve(image, doc):
    return Resolver(image, copy.deepcopy(doc)).run()


def with_bytes(image, at, data):
    m = copy.copy(image)
    b = bytearray(image.img)
    b[at:at + len(data)] = data
    m.img = bytes(b)
    va, size = image.sections['.text']
    m.text = m.img[va:va + size]
    return m


def cover(insns, need):
    """Bytes a detour of `need` bytes relocates: whole instructions from the entry."""
    n = 0
    for i in insns:
        if n >= need:
            break
        n += i.size
    return n


def reach(insns, lo, hi, start, target, removed=None):
    """True when some path from start reaches target without passing removed (direct branches only: an indirect
    jump or a jump out of the function fails the test rather than being skipped)."""
    import capstone
    from capstone import x86
    at = {i.address: i for i in insns}
    seen, todo, first = set(), [start], True
    while todo:
        a = todo.pop()
        if a in seen or a == removed:
            continue
        if a == target and not first:
            return True
        first = False
        seen.add(a)
        i = at.get(a)
        if i is None:
            raise AssertionError(f'{a:#x} is not an instruction start in DrawNode')
        nxt = a + i.size
        if i.mnemonic in ('ret', 'int3', 'ud2'):
            continue
        if i.group(capstone.CS_GRP_JUMP):
            op = i.operands[0]
            if op.type != x86.X86_OP_IMM:
                raise AssertionError(f'{a:#x}: indirect jump in DrawNode ({i.op_str})')
            if not lo <= op.imm < hi:
                raise AssertionError(f'{a:#x}: a jump out of DrawNode ({i.op_str}): the path check needs every block')
            todo.append(op.imm)
            if i.mnemonic == 'jmp':
                continue
        todo.append(nxt)
    return False


def mem_writes(i, disps):
    """Memory operands i writes whose displacement is in disps: [(base reg name, disp)]."""
    from capstone import x86
    out = []
    if i.mnemonic.startswith(('cmp', 'test', 'ucomis', 'comis', 'prefetch', 'lea')):
        return out
    for k, op in enumerate(i.operands):
        if op.type == x86.X86_OP_MEM and op.access & 2 and op.mem.disp in disps:
            out.append((i.reg_name(op.mem.base) if op.mem.base else '', op.mem.disp))
    return out


def burst_checks(build, image, dn, site):
    """4. and 5. on one build's DrawNode."""
    from capstone import x86
    table = pdata(image)
    lo, hi = function_of(image, table, dn)
    check(lo == dn and hi > site + 13, f'{build}: DrawNode\'s unwind data covers {lo:#x}..{hi:#x}')
    insns = disasm(image, lo, hi)
    starts = {i.address for i in insns}
    check(site in starts and site + 8 in starts, f'{build}: the burst reads are instruction starts in DrawNode')
    for off in STORES:
        i = next((x for x in insns if x.address == dn + off), None)
        check(i is not None and i.mnemonic == 'movss' and mem_writes(i, (0xc, 0x10)) and
              mem_writes(i, (0xc, 0x10))[0][0] == 'rdi', f'{build}: DrawNode +{off:#x} stores the entry\'s screen centre')
        check(not reach(insns, lo, hi, lo, site, dn + off),
              f'{build}: every path from DrawNode\'s entry to the burst passes the store at +{off:#x}')
    rdi = {x86.X86_REG_RDI, x86.X86_REG_EDI, x86.X86_REG_DI, x86.X86_REG_DIL}
    sets = [i.address for i in insns if rdi & set(i.regs_access()[1]) and i.mnemonic != 'call']
    between = [hex(w - dn) for w in sets
               if any(reach(insns, lo, hi, dn + st, w) for st in STORES) and reach(insns, lo, hi, w, site)]
    check(sets and not between, f'{build}: no path from the stores to the burst sets RDI (the entry; set at '
          f'{[hex(a - dn) for a in sets]}, the rest is the epilogue)')
    other = [i.address for i in insns if any(w[0] == 'rdi' for w in mem_writes(i, (0xc, 0x10)))
             and i.address - dn not in STORES]
    between = [hex(w - dn) for w in other
               if any(reach(insns, lo, hi, dn + st, w) for st in STORES) and reach(insns, lo, hi, w, site)]
    check(not between, f'{build}: no path from the stores to the burst writes the entry\'s +0xc / +0x10 again '
          f'({[hex(a - dn) for a in other]} elsewhere)')
    # calls on a path from the stores to the burst: those handed the entry (RDI) or the page (RBX) in an argument
    # register write no +0xc / +0x10 at all; the others are handed neither
    args = {x86.X86_REG_RCX, x86.X86_REG_RDX, x86.X86_REG_R8, x86.X86_REG_R9}
    passed, other = [], []
    for k, i in enumerate(insns):
        if i.mnemonic != 'call' or not (reach(insns, lo, hi, dn + STORES[1], i.address) and reach(insns, lo, hi, i.address, site)):
            continue
        given = set()
        for j in reversed(insns[max(0, k - 16):k]):
            if j.mnemonic == 'call':
                break
            if j.mnemonic == 'mov' and len(j.operands) == 2 and j.operands[0].type == x86.X86_OP_REG and \
                    j.operands[0].reg in args and j.operands[1].type == x86.X86_OP_REG and \
                    j.operands[1].reg in (x86.X86_REG_RDI, x86.X86_REG_RBX):
                given.add(j.reg_name(j.operands[1].reg))
        check(i.operands[0].type == x86.X86_OP_IMM, f'{build}: the call at +{i.address - dn:#x} is direct')
        (passed if given else other).append((i.address, i.operands[0].imm, given))
    for at, c, given in passed:
        f = function_of(image, table, c) or leaf(image, c)
        check(f is not None and f[0] == c, f'{build}: callee {c:#x} is a function ({f})')
        hit = [(hex(x.address), w) for x in disasm(image, f[0], f[1]) for w in mem_writes(x, (0xc, 0x10))]
        check(not hit, f'{build}: +{at - dn:#x} calls {c:#x} with {sorted(given)}: it writes no +0xc / +0x10 ({hit})')
    check(len(passed) == 3, f'{build}: three calls between the stores and the burst get the entry or the page '
          f'({len(passed)}); {len(other)} others get neither ({[hex(at - dn) for at, _, _ in other]})')
    head = disasm(image, dn, dn + 64)
    near, far = cover(head, 5), cover(head, 14)
    check(near <= far <= DETOUR_MAX < SITE_AT, f'{build}: a DrawNode detour relocates {near} (rel32) or {far} (abs) '
          f'bytes, the site is {SITE_AT:#x} in')


def normalised(image, lo, n):
    import capstone
    from capstone import x86
    out = []
    for i in disasm(image, lo, lo + n):
        ops = []
        for op in i.operands:
            if op.type == x86.X86_OP_IMM and (i.group(capstone.CS_GRP_JUMP) or i.group(capstone.CS_GRP_CALL)):
                t = op.imm - lo
                ops.append(('to', t if 0 <= t < n else 'out'))
            elif op.type == x86.X86_OP_MEM and op.mem.base == x86.X86_REG_RIP:
                ops.append(('rip',))
            elif op.type == x86.X86_OP_MEM:
                ops.append(('mem', op.mem.base, op.mem.index, op.mem.scale, op.mem.disp))
            elif op.type == x86.X86_OP_IMM:
                ops.append(('imm', op.imm))
            else:
                ops.append(('reg', op.reg))
        out.append((i.address - lo, i.mnemonic, tuple(ops)))
    return out


def one(exe, parts, doc):
    data = Path(exe).read_bytes()
    sha = hashlib.sha256(data).hexdigest()
    build = KNOWN.get(sha)
    print(f'---- client {build} ({sha[:8]})')
    image = Image(exe)
    sites = raw(image, GAME)
    check(len(sites) == 1, f'{build}: Goose\'s 13 bytes occur once in .text ({[hex(s) for s in sites]})')
    check(not raw(image, FIXED), f'{build}: the fixed 13 bytes occur nowhere (the exe is the game\'s)')
    site = sites[0]
    f = function_of(image, pdata(image), site)
    check(f is not None and site - f[0] == SITE_AT, f'{build}: the site is DrawNode +{SITE_AT:#x} '
          f'(function {f[0] if f else 0:#x})')
    dn = f[0]
    found, consts, feats = resolve(image, doc)
    feat = parts['skills-burst.json']['features']['skills.purchase_burst']
    if build not in QUALIFIED:
        check(not feats.get('skills.purchase_burst'), f'{build}: skills.purchase_burst stays off')
        check(not found.get('skills/TreePageDrawNode', {}).get('ok'),
              f'{build}: skills/TreePageDrawNode does not resolve (skills.page_overflow, canvas and look are off too)')
        check(not any(b['exe_sha256'] == sha for b in feat['qualification']['builds']), f'{build}: not qualified')
        burst_checks(build, image, dn, site)     # the same bug there all the same
        SEEN[build] = (image, dn, site)
        return build
    check(bool(feats.get('skills.purchase_burst')), f'{build}: skills.purchase_burst resolves')
    check(found['skills/TreePageDrawNode']['rva'] == dn, f'{build}: skills/TreePageDrawNode is {dn:#x}')
    check(found['skills/TreePageBurst']['rva'] == site, f'{build}: skills/TreePageBurst is the site {site:#x}')
    check(found['skills/TreePageBurstX']['rva'] == site + 4 and found['skills/TreePageBurstY']['rva'] == site + 12,
          f'{build}: skills/TreePageBurstX / Y are its displacement bytes (+4 / +12)')
    own = parts['skills-burst.json']
    for name, sym in own['symbols'].items():
        for st in sym['find']:
            n_in = matches(image, st['pattern'], dn, dn + st['scope']['size'])
            n_all = matches(image, st['pattern'])
            check(len(n_in) == 1 and len(n_all) == 1, f'{build}: {name}\'s pattern matches once in DrawNode and in '
                  f'.text ({len(n_in)} / {len(n_all)}, +{(n_in[0] - dn) if n_in else 0:#x})')
    c = {n: consts[n]['value'] for n in feat['constants']}
    want = {'skills/page.entry_canvas_x': 4, 'skills/page.entry_canvas_y': 8,
            'skills/page.entry_centre_x': 0xc, 'skills/page.entry_centre_y': 0x10}
    check(c == want, f'{build}: canvas-local +4 / +8, screen centre +0xc / +0x10 ({c})')
    check(consts['skills/page.entry_screen_pos']['value'] == c['skills/page.entry_canvas_x'],
          f'{build}: skills/page.entry_canvas_x is skills/page.entry_screen_pos (skills-page.json)')
    check(image.img[site:site + 13] == GAME and image.img[site + 4] == c['skills/page.entry_canvas_x'] and
          image.img[site + 12] == c['skills/page.entry_canvas_y'], f'{build}: the site reads the canvas-local pair')
    row = next((b for b in feat['qualification']['builds'] if b['exe_sha256'] == sha), None)
    check(row is not None and row['steam_build'] == build and row['constants'] == c,
          f'{build}: skills.purchase_burst\'s qualification row is this exe\'s')
    burst_checks(build, image, dn, site)
    # 6. Flameborn Skills first: the same addresses match; another shape: no match, so the feature (which needs all
    # three names) stays off. Pattern-level on a patched copy: the names' only find is the scoped pattern checked above.
    fixed = with_bytes(image, site, FIXED)
    for name, sym in own['symbols'].items():
        if name.startswith('@'):
            continue
        st = sym['find'][0]
        at = matches(fixed, st['pattern'], dn, dn + st['scope']['size'])
        check(len(sym['find']) == 1 and [a + st.get('offset', 0) for a in at] == [found[name]['rva']],
              f'{build}: with the fix already applied {name} matches at the same address')
    other = with_bytes(image, site + 5, b'\x0f\x28\xf1')       # movaps xmm6,xmm1
    st = own['symbols']['skills/TreePageBurst']['find'][0]
    check(not matches(other, st['pattern'], dn, dn + st['scope']['size']) and
          'skills/TreePageBurst' in feat['symbols'],
          f'{build}: 13 bytes of another shape match nothing, so skills.purchase_burst stays off')
    SEEN[build] = (image, dn, site)
    return build


def main(argv):
    exes = [Path(a) for a in argv]
    if not exes:
        env = os.environ.get('KILN_CLIENT_EXE')
        if env:
            exes.append(Path(env))
        for b in (26430625, 27054636, 27063612, 27093864, 27234833, 27410447):
            p = BIN / f'client-{b}' / 'enshrouded.exe'
            if p.is_file() and p not in exes:
                exes.append(p)
    exes = [p for p in exes if p.is_file()]
    if not exes:
        print('SKIP purchase_burst_sigdb_test: no client exe copies given')
        return 0
    parts = {n: d for n, d, _ in compose('client')}
    check('skills-burst.json' in parts and 'skills-burst.json' not in {n for n, _, _ in compose('server')},
          'skills-burst.json is client-only (client.d)')
    doc = {'symbols': {}, 'constants': {}, 'features': {}}
    for d in parts.values():
        for k in ('symbols', 'constants', 'features'):
            doc[k].update(copy.deepcopy(d.get(k, {})))
    # no other DrawNode-scoped pattern pins the two bytes Kiln changes (it would not resolve after the fix)
    pins = []
    for name, d in parts.items():
        for sname, sym in d.get('symbols', {}).items():
            for st in sym.get('find', []):
                if (st.get('scope') or {}).get('symbol') == 'skills/TreePageDrawNode' and name != 'skills-burst.json':
                    pins.append((sname, st['pattern']))
    for exe in exes:
        image, dn, site = SEEN[one(exe, parts, doc)]
        for sname, pattern in pins:
            n = len(pattern.split())
            for at in matches(image, pattern, dn, dn + 1280):
                check(not (at <= site + 4 < at + n or at <= site + 12 < at + n),
                      f'{sname}\'s pattern (+{at - dn:#x}, {n} bytes) does not cover the two bytes')
    if MEASURED in SEEN:
        a, da, _ = SEEN[MEASURED]
        bounds_a = fn_bounds(a)
        ea = function_of(a, pdata(a), da)
        for b in QUALIFIED:
            if b != MEASURED and b in SEEN:
                bb, db, _ = SEEN[b]
                why, _ = same_code(a, da, bb, db, (bounds_a, fn_bounds(bb)))
                check(why is None, f'DrawNode is the same code on {MEASURED} and {b} ({why or "relocations aside"})')
                n = ea[1] - da
                eb = function_of(bb, pdata(bb), db)
                x, y = normalised(a, da, n), normalised(bb, db, n)
                check(eb[1] - db == n and x == y, f'all {n:#x} bytes of DrawNode, the site among them, are the same '
                      f'instructions on {MEASURED} and {b}')
        if 26430625 in SEEN:
            o, do, _ = SEEN[26430625]
            n = ea[1] - da
            check(function_of(o, pdata(o), do)[1] - do == n, f'26430625\'s DrawNode has {MEASURED}\'s size ({n:#x})')
            x, y = normalised(a, da, n), normalised(o, do, n)
            diff = {p[0] for p, q in zip(x, y) if p != q}
            check(len(x) == len(y) and diff == OTHER_BUNDLE and all(not p <= SITE_AT < p + 8 for p in diff),
                  f'26430625\'s DrawNode is {MEASURED}\'s but for the UI bundle offsets at {[hex(p) for p in sorted(diff)]}')
    # the suite's runner shows only this line: name the clients whose bytes were read (a missing exe is skipped)
    print(f'PASS purchase_burst_sigdb_test ({checks} checks; clients {", ".join(str(b) for b in sorted(SEEN, key=str))})')
    return 0


if __name__ == '__main__':
    raise SystemExit(main(sys.argv[1:]))
