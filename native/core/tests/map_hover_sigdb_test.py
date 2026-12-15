#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Static proofs of kiln.map's hover read (sigdb/symbols/client.d/map-hover.json, feature map.hover, lane ge-map-bits,
0.2.0-dev.32.12) on explicit read-only client exes; nothing is run and no file is changed.

    python3 -I native/core/tests/map_hover_sigdb_test.py [client.exe ...]

Without arguments it takes KILN_CLIENT_EXE and the measured clients under /mnt/Dongus/kiln-wave/sfi/out/binaries
(26430625, 27054636, 27063612, 27093864) when they exist; a missing exe is skipped, and with none the test is (Capstone is needed
only when there is an exe). Per exe:
  1. the composed client set resolves map.hover; each pattern of map-hover.json matches exactly once; the build is in the
     feature's qualification and its measured constants are this exe's;
  2. ui/MapHoverTest is in MapCanvas (the function that calls ui/MapCanvasDraw): `mov [rbx+tooltip], rsi; mov
     [rbx+hovered], rsi` (two whole instructions, 8 bytes for the mid's jump; nothing in MapCanvas branches into them),
     then a call of the hit test, which keeps the screen in rbx (`mov rbx, rcx`) and writes the nearest entry to
     [rbx+hovered];
  3. the icon pass MapCanvas calls compares each drawn entry with [r13+hovered] and writes it to [r13+tooltip];
  4. the crosshair window MapCanvas calls with rcx = rbx (the hover card) reads [rsi+tooltip] after `mov rsi, rcx`;
  5. @map/EntryLoca: the name resolver passes the entry's dword [rdi+loca] as edx to the loca lookup, and the measured
     list entry fields (markers/entry.position, .z, .type, .tag) are the ones the hit test reads (x at +position, z at
     +z, the type at +type).
"""
import copy
import hashlib
import json
import os
import struct
import sys
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[3]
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


def check(ok, text):
    global checks
    checks += 1
    if not ok:
        raise AssertionError(text)
    print('PASS ' + text, flush=True)


def cs_imm(n):
    """a displacement as Capstone prints it (decimal up to 9)"""
    return str(n) if 0 <= n <= 9 else f'{n:#x}'


def pdata(img_bytes, image):
    """the exception directory's functions (begin, end, unwind), sorted"""
    pe = struct.unpack_from('<I', img_bytes, 0x3C)[0]
    rva, size = struct.unpack_from('<II', img_bytes, pe + 24 + 112 + 3 * 8)
    out = []
    for i in range(0, size, 12):
        b, e, u = struct.unpack_from('<III', image.img, rva + i)
        if b and e > b:
            out.append((b, e, u))
    return sorted(out)


def root_of(funcs, img, rva):
    f = next((f for f in funcs if f[0] <= rva < f[1]), None)
    for _ in range(20):
        if not f or not (img[f[2]] >> 3) & 4:
            return f
        cnt = img[f[2] + 2]
        beg = struct.unpack_from('<I', img, f[2] + 4 + ((cnt + 1) & ~1) * 2)[0]
        f = next((g for g in funcs if g[0] <= beg < g[1]), None)
    return f


def chunks(funcs, img, root):
    return [f for f in funcs if abs(f[0] - root) < 0x8000 and (root_of(funcs, img, f[0]) or (0,))[0] == root]


def insns(md, img, funcs, root):
    out = []
    for f in chunks(funcs, img, root):
        out.extend(md.disasm(img[f[0]:f[1]], f[0]))
    return sorted(out, key=lambda i: i.address)


def calls_to(image, target):
    img, out = image.img, []
    i, hi = image.text_va, image.text_va + len(image.text)
    while True:
        i = img.find(b'\xe8', i, hi)
        if i < 0:
            return out
        if i + 5 + struct.unpack_from('<i', img, i + 1)[0] == target:
            out.append(i)
        i += 1


def call_target(ins):
    return int(ins.op_str, 16) if ins.mnemonic == 'call' and ins.op_str.startswith('0x') else None


def run(exe):
    from capstone import CS_ARCH_X86, CS_MODE_64, Cs
    raw = Path(exe).read_bytes()
    sha = hashlib.sha256(raw).hexdigest()
    build = KNOWN.get(sha)
    if not build:
        print(f'map hover sigdb: {exe} is not a measured client ({sha[:8]}): skipped')
        return
    print(f'---- client {build} ({sha[:8]})')
    image = Image(exe)
    img = image.img
    md = Cs(CS_ARCH_X86, CS_MODE_64)
    funcs = pdata(raw, image)
    parts = {name: doc for name, doc, _ in compose('client')}
    hov = parts['map-hover.json']
    doc = {'symbols': {}, 'constants': {}, 'features': {}}
    for d in parts.values():
        for k in ('symbols', 'constants', 'features'):
            doc[k].update(copy.deepcopy(d.get(k, {})))
    found, consts, feats = Resolver(image, copy.deepcopy(doc)).run()
    check(bool(feats.get('map.hover')), f'{build}: map.hover resolves')
    for name, sym in hov['symbols'].items():
        for st in sym['find']:
            rx, _, _ = parse(st['pattern'])
            hits, i = 0, image.text_va
            while True:
                m = rx.search(img, i, image.text_va + len(image.text))
                if not m:
                    break
                hits += 1
                i = m.start() + 1
            check(hits == 1, f'{build}: {name}\'s pattern matches exactly once ({hits})')
    feat = hov['features']['map.hover']
    c = {n: consts[n]['value'] for n in feat['constants'] + ['map/screen.hovered']}
    q = feat['qualification']
    row = next((b for b in q['builds'] if b['exe_sha256'] == sha), None)
    check(row is not None and row['steam_build'] == build, f'{build}: map.hover is qualified for this build')
    check(all(c[n] == v for n, v in row['constants'].items()) and set(row['constants']) == set(feat['constants']),
          f'{build}: map.hover\'s measured constants are this exe\'s ({row["constants"]})')
    tooltip, hovered, loca = c['map/screen.tooltip'], c['map/screen.hovered'], c['map/entry.loca']
    pos, z, typ = c['markers/entry.position'], c['markers/entry.z'], c['markers/entry.type']

    # 2. the site, in MapCanvas, before the hit test
    site = found['ui/MapHoverTest']['rva']
    draw = found['ui/MapCanvasDraw']['rva']
    canvas_calls = [a for a in calls_to(image, draw) if root_of(funcs, img, a)]
    canvas = {root_of(funcs, img, a)[0] for a in canvas_calls}
    check(len(canvas) == 1, f'{build}: one function (MapCanvas) calls ui/MapCanvasDraw')
    canvas = canvas.pop()
    check(root_of(funcs, img, site)[0] == canvas, f'{build}: ui/MapHoverTest ({site:#x}) is in MapCanvas ({canvas:#x})')
    at = list(md.disasm(img[site:site + 32], site))[:4]
    check(at[0].mnemonic == 'mov' and at[0].op_str == f'qword ptr [rbx + {cs_imm(tooltip)}], rsi' and at[0].size == 4 and
          at[1].mnemonic == 'mov' and at[1].op_str == f'qword ptr [rbx + {cs_imm(hovered)}], rsi' and at[1].size == 4,
          f'{build}: the site clears [rbx+{tooltip:#x}] (the tooltip entry) and [rbx+{hovered:#x}] (the hovered one): '
          f'two whole 4-byte instructions for the mid\'s 5-byte jump')
    code = insns(md, img, funcs, canvas)
    into = [i for i in code if i.mnemonic.startswith('j') and i.op_str.startswith('0x') and
            site < int(i.op_str, 16) < site + 8]
    check(not into, f'{build}: nothing in MapCanvas branches into the mid\'s window')
    hit = call_target(at[2])
    check(hit is not None, f'{build}: the site is followed by the call of the hit test ({hit and hex(hit)})')
    hcode = list(md.disasm(img[hit:hit + 0x600], hit))
    head = hcode[:8]
    check(any(i.mnemonic == 'mov' and i.op_str == 'rbx, rcx' for i in head),
          f'{build}: the hit test keeps the screen (rcx) in rbx')
    writes = [i for i in hcode[:400] if i.mnemonic == 'mov' and i.op_str.startswith(f'qword ptr [rbx + {cs_imm(hovered)}], r')]
    check(bool(writes), f'{build}: the hit test writes the nearest entry to [rbx+{hovered:#x}] ({len(writes)} write)')
    # the hit test's entries are list entries: it reads x at +position and z at +z (fixed point, cvtsi2ss)
    reads_pos = any(i.mnemonic == 'cvtsi2ss' and i.op_str.endswith(f'+ {cs_imm(pos)}]') for i in hcode[:400])
    reads_z = any(i.mnemonic == 'cvtsi2ss' and i.op_str.endswith(f'+ {cs_imm(z)}]') for i in hcode[:400])
    check(reads_pos and reads_z, f'{build}: the hit test reads an entry\'s x at +{pos:#x} and z at +{z:#x}')

    # 3. the icon pass: compares each entry with the hovered one and makes it the tooltip entry
    called = {call_target(i) for i in code} - {None}
    passes = []
    for t in called:
        r = root_of(funcs, img, t)
        if not r or r[0] != t:
            continue
        body = insns(md, img, funcs, t)
        cmp = any(i.mnemonic == 'cmp' and i.op_str.startswith(f'qword ptr [r13 + {cs_imm(hovered)}], r') for i in body)
        put = any(i.mnemonic == 'mov' and i.op_str.startswith(f'qword ptr [r13 + {cs_imm(tooltip)}], r') for i in body)
        if cmp and put:
            passes.append(t)
    check(len(passes) == 1, f'{build}: MapCanvas calls one icon pass that compares an entry with [r13+{hovered:#x}] '
                            f'and writes it to [r13+{tooltip:#x}] ({[hex(p) for p in passes]})')

    # 4. the crosshair window (the hover card), called with rcx = rbx, reads the tooltip entry
    cross = []
    for k in range(1, len(code)):
        t = call_target(code[k])
        if t is None or not (code[k - 1].mnemonic == 'mov' and code[k - 1].op_str == 'rcx, rbx'):
            continue
        body = list(md.disasm(img[t:t + 0x400], t))
        if any(i.mnemonic == 'mov' and i.op_str == 'rsi, rcx' for i in body[:24]) and \
                any(i.mnemonic == 'mov' and i.op_str.endswith(f', qword ptr [rsi + {cs_imm(tooltip)}]') for i in body):
            cross.append(t)
    check(len(cross) >= 1, f'{build}: MapCanvas passes the screen (rcx = rbx) to the crosshair window, which reads '
                           f'[rsi+{tooltip:#x}] ({[hex(t) for t in cross]})')
    read_site = found['ui/MapHoverRead']['rva']
    check(read_site in cross and root_of(funcs, img, read_site)[0] == read_site,
          f'{build}: ui/MapHoverRead is that hover-card entry; rcx is the live map screen')
    entry = list(md.disasm(img[read_site:read_site + 32], read_site))
    check([(i.mnemonic, i.op_str) for i in entry[:3]] ==
          [('mov', 'rax, rsp'), ('push', 'rbp'), ('push', 'rbx')] and sum(i.size for i in entry[:3]) == 5,
          f'{build}: the mid replaces three whole position-independent entry instructions (5 bytes)')
    # The long-jump fallback also contains only position-independent prologue instructions (through lea rbp,[rax-...]).
    patch_end = read_site
    for i in entry:
        if patch_end - read_site >= 14:
            break
        check(not i.mnemonic.startswith(('j', 'call', 'ret')) and 'rip' not in i.op_str,
              f'{build}: long-jump window instruction {i.address:#x} is position independent')
        patch_end += i.size
    body = insns(md, img, funcs, read_site)
    into = [i for i in body if i.mnemonic.startswith('j') and i.op_str.startswith('0x') and
            read_site < int(i.op_str, 16) < patch_end]
    check(not into, f'{build}: the hover card has no branch into the relocated prologue')

    # 5. the name's loca tag
    rx, _, _ = parse(hov['symbols']['@map/EntryLoca']['find'][0]['pattern'])
    pr = rx.search(img, image.text_va, image.text_va + len(image.text)).start()
    near = list(md.disasm(img[pr:pr + 64], pr))
    check(near[0].mnemonic == 'cmp' and near[0].op_str == f'dword ptr [rdi + {cs_imm(loca)}], 0',
          f'{build}: the name resolver tests the entry\'s loca tag (dword +{loca:#x}) for 0')
    lk = [k for k, i in enumerate(near) if i.mnemonic == 'mov' and i.op_str == f'edx, dword ptr [rdi + {cs_imm(loca)}]']
    check(bool(lk) and any(i.mnemonic == 'call' for i in near[lk[0]:lk[0] + 3]),
          f'{build}: and passes it as edx to the loca lookup')
    check(z == pos + 16 and typ not in (pos, z, loca, tooltip) and c['markers/entry.tag'] not in (pos, z, typ, loca),
          f'{build}: the entry fields Kiln copies are apart (x, y at +{pos:#x}, z at +{z:#x}, type +{typ:#x}, '
          f'marker +{c["markers/entry.tag"]:#x}, name +{loca:#x})')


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
        print('map hover sigdb: no client exe: skipped')
        return 0
    try:
        import capstone  # noqa: F401
    except ImportError:
        print('map hover sigdb: Capstone is not installed: skipped')
        return 0
    for exe in exes:
        run(exe)
    print(f'map hover sigdb: {checks} checks passed')
    return 0


if __name__ == '__main__':
    sys.exit(main(sys.argv[1:]))
