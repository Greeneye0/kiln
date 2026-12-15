#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Static proofs of kiln.skills.canvas's names (sigdb/symbols/client.d/skills-canvas.json, feature skills.canvas, lane
gel-skilltree, 0.2.0-dev.32.14) on explicit read-only client exes; nothing is run and no file is changed.

    python3 -I native/services/skills/tests/canvas_sigdb_test.py [client.exe ...]

Without arguments it takes KILN_CLIENT_EXE and the five measured clients under /mnt/Dongus/kiln-wave/sfi/out/binaries
(26430625, 27054636, 27063612, 27093864, 27234833, 27410447) when available. Missing files are skipped. Per exe:
  1. every pattern of skills-canvas.json matches exactly once (the page's state lookups inside skills/TreePage);
  2. on 27054636, 27063612, 27093864, 27234833 and 27410447 the composed client set resolves skills.canvas, the tree lookup calls Kiln's own
     ui/UiFrameState and ui/UiStateIsNew, and the captured hashes and sizes are the ones GreeneyeDS' Find has for the
     build of 2026-12-01 (find-enshrouded src/skills.cpp: tree 0x63a805ac6a134425 / 0x5e08, canvas 0x533fcbac610aea36);
  3. the qualification lists those five builds. Each row matches its executable's measured constants and the
     fixed constants in the symbol file.
  4. on 26430625 (another layout: Find's notes give it other hashes and offsets) the canvas lookup does not resolve, so
     the feature is off there;
  5. with 27054636 and 27063612 both given (review-gel-skilltree: why 27054636 qualifies on static evidence alone): the
     feature's functions (skills/TreePage, the probe's four, ui/UiFrameState, ui/UiStateIsNew) and every function they
     call are the same instructions on both, byte for byte but for relocations (rel32 targets out of the function,
     rip-relative displacements, image-relative table addresses that moved with their section or function);
  6. with 27063612 and 27093864 both given (int3214: why 27093864, the December 3 hotfix client, qualifies on static
     evidence alone): the same comparison between those two. The test also compares 27093864 with 27234833, then 27234833 with 27410447.
"""
import copy
import hashlib
import os
import sys
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / 'tools/sigport'))
from peimg import Image  # noqa: E402
from sides import compose  # noqa: E402
from sigdb_check import Resolver, parse  # noqa: E402

BIN = Path('/mnt/Dongus/kiln-wave/sfi/out/binaries')
KNOWN = {'5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77': 26430625,
         '9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c': 27054636,
         '20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d': 27063612,
         '12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33': 27093864,
         '598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6': 27234833,
         '189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478': 27410447}
checks = 0
SAME_CODE = ((27054636, 27063612), (27063612, 27093864), (27093864, 27234833), (27234833, 27410447))  # the builds whose page code is compared (5., 6.)
QUALIFIED = (27054636, 27063612, 27093864, 27234833, 27410447)


def check(ok, text):
    global checks
    checks += 1
    if not ok:
        raise AssertionError(text)
    print('PASS ' + text, flush=True)


def hits(image, pattern, lo=None, hi=None):
    rx, _, _ = parse(pattern)
    n, i = 0, image.text_va if lo is None else lo
    end = image.text_va + len(image.text) if hi is None else hi
    while True:
        m = rx.search(image.img, i, end)
        if not m:
            return n
        n += 1
        i = m.start() + 1


def fn_bounds(image):
    """.pdata: sorted (begin, end) of every function."""
    import struct
    va, size = image.sections['.pdata']
    rows = []
    for off in range(va, va + size, 12):
        b, e, _ = struct.unpack_from('<III', image.img, off)
        if b == 0:
            break
        rows.append((b, e))
    return sorted(rows)


def same_code(a, ra, b, rb, bounds):
    """(None, callee pairs) when the functions at ra / rb are the same instructions but for relocations, else (why, [])."""
    import bisect
    import struct
    import capstone
    from capstone import x86
    md = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)
    md.detail = True

    def fn(img, rows, rva):
        i = bisect.bisect_right([r[0] for r in rows], rva) - 1
        if i >= 0 and rows[i][0] <= rva < rows[i][1]:
            return rva, rows[i][1]
        # no unwind data (a leaf or a thunk): to its first ret, or a jump out of it
        for i in md.disasm(img.img[rva:rva + 0x400], rva):
            out = i.mnemonic == 'jmp' and not (i.operands[0].type == x86.X86_OP_IMM and rva <= i.operands[0].imm < rva + 0x400)
            if i.mnemonic in ('ret', 'int3') or out:
                return rva, i.address + i.size
        return None

    fa, fb = fn(a, bounds[0], ra), fn(b, bounds[1], rb)
    if not fa or not fb or fa[1] - fa[0] != fb[1] - fb[0]:
        return f'size {fa} / {fb}', []
    delta, lo, hi = rb - ra, fa[0], fa[1]

    def sec(img, rva):
        return next((n for n, (v, z) in img.sections.items() if v <= rva < v + z), None)

    ia, ib = list(md.disasm(a.img[lo:hi], lo)), list(md.disasm(b.img[rb:rb + hi - lo], rb))
    # a jump table inside the function: code before it; its words equal or moved with the function
    tables = [i.disp & 0xffffffff for i in ia if i.disp_size == 4 and lo <= (i.disp & 0xffffffff) < hi and
              not any(op.type == x86.X86_OP_MEM and op.mem.base == x86.X86_REG_RIP for op in i.operands)]
    end = min(tables) if tables else hi
    for off in range(end - lo, hi - lo - 3, 4):
        wa, wb = struct.unpack_from('<I', a.img, lo + off)[0], struct.unpack_from('<I', b.img, rb + off)[0]
        if wa != wb and not (lo <= wa < hi and wb - wa == delta):
            return f'table word +{off:#x}', []
    ia, ib = [i for i in ia if i.address < end], [i for i in ib if i.address < end + delta]
    if len(ia) != len(ib):
        return f'{len(ia)} / {len(ib)} instructions', []
    calls = []
    for x, y in zip(ia, ib):
        bx, by = bytearray(x.bytes), bytearray(y.bytes)
        if x.size != y.size:
            return f'+{x.address - lo:#x}: {x.mnemonic} / {y.mnemonic}', []
        if x.disp_size and any(op.type == x86.X86_OP_MEM and op.mem.base == x86.X86_REG_RIP for op in x.operands):
            bx[x.disp_offset:x.disp_offset + 4] = by[y.disp_offset:y.disp_offset + 4] = b'\0' * 4
        elif x.disp_size == 4 and y.disp_size == 4 and x.disp != y.disp:
            da, db = x.disp & 0xffffffff, y.disp & 0xffffffff
            if (lo <= da < hi and db - da == delta) or (sec(a, da) not in (None, '.text') and sec(a, da) == sec(b, db)):
                bx[x.disp_offset:x.disp_offset + 4] = by[y.disp_offset:y.disp_offset + 4] = b'\0' * 4
        if x.imm_size and (x.group(capstone.CS_GRP_CALL) or x.group(capstone.CS_GRP_JUMP)) and x.operands and \
                x.operands[0].type == x86.X86_OP_IMM and not lo <= x.operands[0].imm < hi:
            bx[x.imm_offset:x.imm_offset + x.imm_size] = by[y.imm_offset:y.imm_offset + y.imm_size] = b'\0' * x.imm_size
            calls.append((x.operands[0].imm, y.operands[0].imm))
        if bx != by:
            return f'+{x.address - lo:#x}: {x.mnemonic} {x.op_str} / {y.mnemonic} {y.op_str}', []
    return None, calls


def one(exe, parts, doc):
    raw = Path(exe).read_bytes()
    sha = hashlib.sha256(raw).hexdigest()
    build = KNOWN.get(sha)
    print(f'---- client {build} ({sha[:8]})')
    image = Image(exe)
    own = parts['skills-canvas.json']
    feat = own['features']['skills.canvas']
    found, consts, feats = Resolver(image, copy.deepcopy(doc)).run()
    SEEN[build] = (image, found)
    if build == 26430625:
        check(not feats.get('skills.canvas'), f'{build}: skills.canvas stays off (the canvas lookup has another shape)')
        return
    check(bool(feats.get('skills.canvas')), f'{build}: skills.canvas resolves')
    page = found['skills/TreePage']['rva']
    for name, sym in own['symbols'].items():
        for st in sym['find']:
            scope = st.get('scope')
            lo = page if scope else None
            hi = page + scope['size'] if scope else None
            n = hits(image, st['pattern'], lo, hi)
            check(n == 1, f'{build}: {name}\'s pattern matches exactly once{" in the page" if scope else ""} ({n})')
    c = {n: consts[n]['value'] for n in feat['constants']}
    tree = (c['skills/tree.hash_hi'] & 0xffffffff) << 32 | (c['skills/tree.hash_lo'] & 0xffffffff)
    canvas = (c['skills/canvas.hash_hi'] & 0xffffffff) << 32 | (c['skills/canvas.hash_lo'] & 0xffffffff)
    check(tree == 0x63a805ac6a134425 and c['skills/tree.state_size'] == 0x5e08, f'{build}: the tree block is Find\'s (hash, size)')
    check(canvas == 0x533fcbac610aea36, f'{build}: the canvas block is Find\'s (hash)')
    for name, d in own['constants'].items():
        if 'value' in d:
            check(c[name] == d['value'], f'{build}: {name} = {d["value"]:#x}')
    row = next((b for b in feat['qualification']['builds'] if b['exe_sha256'] == sha), None)
    if build in QUALIFIED:
        check(row is not None and row['steam_build'] == build, f'{build}: skills.canvas is qualified for this build')
        check(set(row['constants']) == set(feat['constants']) and all(c[n] == v for n, v in row['constants'].items()),
              f'{build}: skills.canvas\'s measured constants are this exe\'s')
    else:
        check(row is None, f'{build}: skills.canvas is not qualified (Find\'s offsets were measured on 27063612)')


SEEN = {}


def same_page_code(feat, pair):
    """5. and 6.: the feature's functions and their callees are the same code on the pair's two builds."""
    (a, fa), (b, fb) = SEEN[pair[0]], SEEN[pair[1]]
    bounds = (fn_bounds(a), fn_bounds(b))
    roots = [n for n in feat['symbols'] if not n.startswith('@') and n != 'ui/UiApp']
    pairs, n = [], 0
    for name in roots:
        why, calls = same_code(a, fa[name]['rva'], b, fb[name]['rva'], bounds)
        check(why is None, f'{name} is the same code on {pair[0]} and {pair[1]} ({why or "relocations aside"})')
        pairs += [(name, x, y) for x, y in calls]
    seen = set()
    for name, x, y in pairs:
        if x in seen:
            continue
        seen.add(x)
        why, _ = same_code(a, x, b, y, bounds)
        if why is not None:
            check(False, f'{name}\'s callee {x:#x} / {y:#x} is the same code ({why})')
        n += 1
    check(n > 0, f'the {n} functions they call are the same code on both')


def main(argv):
    exes = list(argv) if argv else []
    if not exes:
        if os.environ.get('KILN_CLIENT_EXE'):
            exes.append(os.environ['KILN_CLIENT_EXE'])
        for b in ('client-26430625', 'client-27054636', 'client-27063612', 'client-27093864', 'client-27234833', 'client-27410447'):
            p = BIN / b / 'enshrouded.exe'
            if p.is_file():
                exes.append(str(p))
    exes = [e for e in dict.fromkeys(exes) if Path(e).is_file()]
    if not exes:
        print('skills canvas sigdb: no client exe: skipped')
        return 0
    parts = {name: d for name, d, _ in compose('client')}
    check('skills-canvas.json' not in {n for n, _, _ in compose('server')}, 'the file is client-only (client.d)')
    doc = {'symbols': {}, 'constants': {}, 'features': {}}
    for d in parts.values():
        for k in ('symbols', 'constants', 'features'):
            doc[k].update(copy.deepcopy(d.get(k, {})))
    for exe in exes:
        one(exe, parts, doc)
    for pair in SAME_CODE:
        if all(b in SEEN for b in pair):
            same_page_code(parts['skills-canvas.json']['features']['skills.canvas'], pair)
    print(f'skills canvas sigdb: {checks} checks passed')
    return 0


if __name__ == '__main__':
    sys.exit(main(sys.argv[1:]))
