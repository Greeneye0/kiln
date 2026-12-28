#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Static proofs of kiln.map's held map, selected marker and hover card (sigdb/symbols/client.d/map-hold.json), of the
map's look (map-look.json) and of its filters and player arrows (map-reads.json) (Kiln 1.0, kiln#453) on explicit
read-only client exes; nothing is run and no file is changed.

    python3 -I native/core/tests/map_hold_look_sigdb_test.py [client.exe ...]

Without arguments it takes KILN_CLIENT_EXE and the measured clients under /mnt/Dongus/kiln-wave/sfi/out/binaries when they
exist (a missing exe is skipped). Always (no exe needed): every sigdb name the three .cpp files read is gated by a feature
of its file; no name is declared twice; every feature is qualified (static) on clients 27234833 and 27410447 with the
measured values; each has its capability row in sigdb/capabilities/map.json with the C# names.
Per exe (the whole client sigdb is resolved: a minute or two):
  1. the features resolve; each pattern matches exactly once (in its scope); the qualification's values are this exe's;
  2. the hooks: ui/MapViewportUpdate and markers/TooltipTexts are function starts, ui/MapInput calls the first and the
     hover card the second; every mid's window holds whole instructions, nothing rip-relative and no branch target;
  3. the terrain: the skip target is after the terrain's start in the same function, and the two tests right before the
     start both branch to it;
  4. the fog: the grey is stored into the command the colour mid finds in rax; the two mids lie in ui/MapCanvasDraw;
  5. the selected marker: ui/MapInput reads the screen's view block, menu and selected entry it was given in rdx.
"""
import copy
import hashlib
import json
import os
import re
import struct
import sys
from pathlib import Path

import capstone

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / 'tools/sigport'))
from peimg import Image  # noqa: E402
from sides import compose  # noqa: E402
from sigdb_check import Resolver, parse  # noqa: E402

BIN = Path('/mnt/Dongus/kiln-wave/sfi/out/binaries')
KNOWN = {'598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6': 27234833,
         '189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478': 27410447}
SRC = 'native/core/src/services/'
FILES = {'map-hold.json': (SRC + 'ui_map_hold.cpp', ('map.hold', 'map.select', 'map.card')),
         'map-look.json': (SRC + 'ui_map_look.cpp', ('map.fog_look', 'map.hide_terrain', 'map.arrow_tint')),
         'map-reads.json': (SRC + 'ui_map_reads.cpp', ('map.filters', 'map.players'))}
MEASURED = {'map/screen.view': 8, 'map/screen.menu': 0xf8, 'map/screen.selected': 0x542e8, 'map/screen.place': 0x38,
            'map/screen.anchor': 0xe0, 'map/view.press': 0x64, 'map/view.press_last': 0x68, 'map/view.glide': 0x158,
            'map/fog.grey': 0x3e2cacad, 'map/fog.quad': 0x1710, 'map/arrow.colour': 0x34, 'map/filters.count': 0x4121b0,
            'map/filters.list': 0x412070, 'map/filter.on': 5}
MIDS = ('ui/MapFogColour', 'ui/MapFogQuad', 'ui/MapTerrainLayer', 'ui/MapArrowDraw')
md = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)
checks = 0


def check(ok, text):
    global checks
    checks += 1
    if not ok:
        raise AssertionError(text)
    print('PASS ' + text, flush=True)


parts = {name: doc for name, doc, _ in compose('client')}
caps = json.loads((ROOT / 'sigdb/capabilities/map.json').read_text())['capabilities']
declared_values = {}
for fname, (src, features) in FILES.items():
    doc = parts[fname]
    used = set(re.findall(r'"((?:map|ui|markers)/[A-Za-z0-9_.]+)"', (ROOT / src).read_text()))
    gated = {n for f in features for key in ('symbols', 'constants') for n in doc['features'][f][key]}
    check(used and used <= gated, f'{Path(src).name} reads only names its features gate ({sorted(used - gated)})')
    check(set(doc['features']) == set(features), f'{fname} declares {", ".join(features)}')
    mine = set(doc['symbols']) | set(doc.get('constants', {}))
    twice = sorted(n for n in mine for o, d in parts.items() if o != fname and
                   (n in d.get('symbols', {}) or n in d.get('constants', {})))
    check(not twice, f'no name of {fname} is declared by another file ({twice})')
    for f in features:
        q = doc['features'][f]['qualification']
        check(q['level'] == 'static' and q['side'] == 'client' and
              [(b['steam_build'], KNOWN.get(b['exe_sha256'])) for b in q['builds']] == [(27234833,) * 2, (27410447,) * 2] and
              all(set(b['constants']) == set(doc['features'][f]['constants']) for b in q['builds']) and
              all(b['constants'][n] == v for b in q['builds'] for n, v in MEASURED.items() if n in b['constants']),
              f'{f} is qualified (static) on both clients, with the measured values')
        declared_values[f] = {b['steam_build']: b['constants'] for b in q['builds']}
        row = caps.get(f, {})
        check(row.get('kind') == 'sigdb-feature' and row.get('sides') == ['client'] and
              any(a.startswith(('Map.', 'MapFog.', 'MapLayer')) for a in row.get('api', [])),
              f'{f} has its capability row with its C# names')


def hits_of(image, pattern, lo=None, hi=None):
    rx, _, _ = parse(pattern)
    i = image.text_va if lo is None else lo
    hi = image.text_va + len(image.text) if hi is None else hi
    out = []
    while m := rx.search(image.img, i, hi):
        out.append(m.start())
        i = m.start() + 1
    return out


def helpers():
    """pdata, root_of, chunks and calls_to of map_control_sigdb_test.py (its module runs on import only with exes)"""
    src = Path(__file__).with_name('map_control_sigdb_test.py').read_text()
    ns = {'struct': struct}
    for name in ('pdata', 'root_of', 'chunks', 'calls_to'):
        m = re.search(rf'^def {name}\(.*?(?=^def |^exes = )', src, re.S | re.M)
        exec(m.group(0), ns)  # noqa: S102 - the repo's own test helpers
    return ns


def targets(img, lo, hi):
    """every branch and call target of a linear sweep of [lo, hi): too many rather than too few"""
    return {int(i.op_str, 16) for i in md.disasm(bytes(img[lo:hi]), lo)
            if (i.mnemonic.startswith('j') or i.mnemonic == 'call') and i.op_str.startswith('0x')}


def window(img, at):
    """the whole instructions a 5-byte jump at `at` replaces"""
    out = []
    for i in md.disasm(bytes(img[at:at + 32]), at):
        out.append(i)
        if i.address + i.size >= at + 5:
            return out
    raise AssertionError(f'no window at {at:#x}')


def run(exe, h):
    raw = Path(exe).read_bytes()
    sha = hashlib.sha256(raw).hexdigest()
    build = KNOWN.get(sha)
    if not build:
        print(f'map hold/look sigdb: {exe} ({sha[:8]}) is not a qualified client: these features stay off there')
        return
    print(f'---- client {build} ({sha[:8]})')
    image = Image(exe)
    img = image.img
    funcs = h['pdata'](raw, image)
    doc = {'symbols': {}, 'constants': {}, 'features': {}}
    for d in parts.values():
        for k in doc:
            doc[k].update(copy.deepcopy(d.get(k, {})))
    for f in doc['features'].values():
        f.pop('qualification', None)
    found, consts, feats = Resolver(image, copy.deepcopy(doc)).run()
    rva = {n: r['rva'] for n, r in found.items() if isinstance(r, dict) and r.get('ok') and isinstance(r.get('rva'), int)}
    val = {n: c['value'] for n, c in consts.items() if c.get('ok') and 'value' in c}

    # 1. resolution, the values, each pattern once
    for fname, (_, features) in FILES.items():
        for f in features:
            check(feats.get(f), f'{build}: {f} resolves')
            wrong = {n: (v, val.get(n)) for n, v in declared_values[f][build].items() if val.get(n) != v}
            check(not wrong, f'{build}: the qualified values of {f} are this exe\'s ({wrong})')
        for name, sym in parts[fname]['symbols'].items():
            for st in sym['find']:
                lo = rva[st['scope']['symbol']] if 'scope' in st else None
                n = len(hits_of(image, st['pattern'], lo, lo and lo + st['scope']['size'] + 64))
                check(n == 1, f'{build}: {name}\'s pattern matches exactly once ({n})')

    # 2. the hooks
    starts = {f[0] for f in funcs}
    view, texts, inp, card = (rva[n] for n in ('ui/MapViewportUpdate', 'markers/TooltipTexts', 'ui/MapInput',
                                               'ui/MapHoverRead'))
    check(view in starts and texts in starts, f'{build}: both linked functions are function starts ({view:#x}, {texts:#x})')
    check(any(h['root_of'](funcs, img, c)[0] == inp for c in h['calls_to'](image, view)),
          f'{build}: ui/MapInput {inp:#x} calls ui/MapViewportUpdate')
    check(any(h['root_of'](funcs, img, c)[0] == card for c in h['calls_to'](image, texts)),
          f'{build}: the hover card {card:#x} calls markers/TooltipTexts')
    for name in MIDS:
        at = rva[name]
        root = h['root_of'](funcs, img, at)[0]
        win = window(img, at)
        end = win[-1].address + win[-1].size
        check(not any('rip' in i.op_str for i in win), f'{build}: {name} {at:#x}: nothing rip-relative in the window')
        check(not any(at < t < end for t in targets(img, root, at + 0x1000)), f'{build}: {name}: no branch lands inside the window')

    # 3. the terrain
    draw, start, skip = rva['ui/MapCanvasDraw'], rva['ui/MapTerrainLayer'], rva['ui/MapTerrainSkip']
    check(h['root_of'](funcs, img, start)[0] == draw and h['root_of'](funcs, img, skip)[0] == draw and skip > start,
          f'{build}: the terrain\'s start {start:#x} and what follows it {skip:#x} are in ui/MapCanvasDraw')
    gates = hits_of(image, parts['map-look.json']['symbols']['@map/TerrainGates']['find'][0]['pattern'], draw)[0]
    jumps = [i for i in md.disasm(bytes(img[gates:start]), gates) if i.op_str == hex(skip)]
    check(len(jumps) == 2, f'{build}: the game\'s two tests before the terrain both go on at {skip:#x} ({len(jumps)})')

    # 4. the fog
    colour, quad = rva['ui/MapFogColour'], rva['ui/MapFogQuad']
    check(h['root_of'](funcs, img, colour)[0] == draw and h['root_of'](funcs, img, quad)[0] == draw and start < skip <= colour < quad,
          f'{build}: the unexplored area is drawn after the terrain: colour {colour:#x}, quad {quad:#x}')
    grey = struct.unpack('<f', struct.pack('<I', val['map/fog.grey']))[0]
    check(0 < grey < 0.5 and struct.pack('<I', val['map/fog.grey']) in bytes(img[colour - 64:colour]),
          f'{build}: its colour, the grey {grey:.4f}, is stored right before the colour mid')

    stores = bytes(img[colour - 20:colour])
    word = struct.pack('<I', val['map/fog.grey'])
    check(stores == b'\xc7\x00' + word + b'\xc7\x40\x04' + word + b'\xc7\x40\x08' + word and
          bytes(img[colour:colour + 5]) == bytes.fromhex('f3 0f 11 50 0c'),
          f'{build}: three grey stores at rax through rax+8 followed by movss [rax+12], xmm2')
    disp = struct.pack('<I', val['map/fog.quad'])
    check(bytes(img[quad:quad + 7]) == b'\x4c\x8b\x8d' + disp and
          b'\xc7\x85' + disp + b'\xff' * 4 in bytes(img[quad - 64:quad]),
          f'{build}: the white quad colour at rbp+{val["map/fog.quad"]:#x} is read into r9')
    arrow = rva['ui/MapArrowDraw']
    canvas = h['root_of'](funcs, img, arrow)[0]
    check(any(h['root_of'](funcs, img, c)[0] == canvas for c in h['calls_to'](image, rva['markers/MapPlayers'])) and
          b'\xc7\x45' + bytes([val['map/arrow.colour']]) + b'\xff' * 4 in bytes(img[arrow - 1024:arrow]) and
          bytes(img[arrow - 512:arrow]).count(b'\x48\x89\x4d' + bytes([val['map/arrow.colour']])) >= 2 and
          bytes(img[arrow:arrow + 6]) == bytes.fromhex('45 33 c0 48 8d 55') and
          bytes.fromhex('f3 41 0f 10 44 3e 28') in bytes(img[arrow:arrow + 32]),
          f'{build}: arrow colour at rbp+{val["map/arrow.colour"]:#x} initialized and set by both branches, row at r14+rdi')

    # 5. the map screen
    head = bytes(img[inp:inp + 0x80])
    check(b'\x4c\x8b\x6a' + bytes([val['map/screen.view']]) in head and
          b'\x0f\xb6\x82' + struct.pack('<I', val['map/screen.menu']) in head and
          b'\x4c\x8b\xb2' + struct.pack('<I', val['map/screen.selected']) in head,
          f'{build}: ui/MapInput reads the view block, the menu and the selected entry from its map screen (rdx)')


exes = sys.argv[1:] or [p for p in [os.environ.get('KILN_CLIENT_EXE')] +
                        [str(BIN / f'client-{b}/enshrouded.exe') for b in (27234833, 27410447)]
                        if p and Path(p).is_file()]
if not exes:
    print(f'map hold/look sigdb: {checks} passed; no client exe, the per-build checks skipped')
    sys.exit(0)
hs = helpers()
for exe in dict.fromkeys(exes):
    run(exe, hs)
print(f'map hold/look sigdb: {checks} passed, 0 failed')
