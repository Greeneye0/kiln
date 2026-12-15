#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Static proofs of kiln.map v3 and kiln.markers.map v2 (sigdb/symbols/client.d/map-native.json, lane gel-native-map) on
explicit read-only client exes; nothing is run and no file is changed.

    python3 -I native/core/tests/map_native_sigdb_test.py [client.exe ...]

Without arguments it takes KILN_CLIENT_EXE and the measured clients under /mnt/Dongus/kiln-wave/sfi/out/binaries
when they exist (a missing exe is skipped). Always (no exe needed): every sigdb name ui_map_native.cpp reads is gated by
map.fog, map.fog.reveal or map.zoom. Per exe:
  1. map.fog, map.fog.reveal and markers.game_hidden resolve; each pattern of map-native.json matches exactly once; the
     build is in each feature's qualification and its measured constants are this exe's;
  2. FogDiscover has one caller (the fog_of_war system, as the RE notes say) and the two probes sit inside it;
     map/FogTexelScale is a float 1 / 2^k in a read-only section (0.125: 8 m a texel); tile_shift = 2 x edge_shift;
  3. the hidden-marker mid (markers/ReplicateHiddenTest): its first instruction is 5 bytes (the jump kiln.hooks writes),
     nothing in the function branches into it, and the redirect target site + 10 + markers/replicate.no_state is the
     instruction both of the site's je's skip to or past: the no-visibility je lands there.
"""
import copy
import hashlib
import importlib.util
import os
import re
import struct
import sys
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / 'tools/sigport'))
from peimg import Image  # noqa: E402
from sides import compose  # noqa: E402
from sigdb_check import Resolver, parse  # noqa: E402

spec = importlib.util.spec_from_file_location('mct', Path(__file__).with_name('map_control_sigdb_test.py'))
BIN = Path('/mnt/Dongus/kiln-wave/sfi/out/binaries')
KNOWN = {'5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77': 26430625,
         '9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c': 27054636,
         '20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d': 27063612,
         '12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33': 27093864,
         '598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6': 27234833,
         '189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478': 27410447}
FEATURES = ('map.fog', 'map.fog.reveal', 'markers.game_hidden', 'map.markers.refresh', 'markers.game_visibility')
checks = 0


def check(ok, text):
    global checks
    checks += 1
    if not ok:
        raise AssertionError(text)
    print('PASS ' + text, flush=True)


def helpers():
    """pdata, root_of, chunks and calls_to of map_control_sigdb_test.py (its module runs on import only with exes)"""
    src = Path(spec.origin).read_text()
    ns = {'struct': struct}
    for name in ('pdata', 'root_of', 'chunks', 'calls_to'):
        m = re.search(rf'^def {name}\(.*?(?=^def |^exes = )', src, re.S | re.M)
        exec(m.group(0), ns)  # noqa: S102 - the repo's own test helpers
    return ns


parts = {name: doc for name, doc, _ in compose('client')}
nat = parts['map-native.json']
ctl = parts['map-control.json']
rules = parts['rules.json']
code = (ROOT / 'native/core/src/services/ui_map_native.cpp').read_text()
used = {u for u in re.findall(r'"((?:map|rules)/[A-Za-z0-9_.]+)"', code) if not u.startswith('map.fog/')}
gated = set()
for f in ('map.fog', 'map.fog.reveal', 'map.markers.refresh'):
    gated |= set(nat['features'][f]['symbols']) | set(nat['features'][f]['constants'])
gated |= {'map/FogTexelScale'}  # captured by @map/FogDiscover.head (a rel32 hole of a map.fog symbol)
gated |= set(ctl['features']['map.zoom']['symbols']) | set(ctl['features']['map.zoom']['constants'])
check(used and used <= gated, f'ui_map_native.cpp reads only gated names ({sorted(used)})')
check('rules/client.FogDiscover' in rules['symbols'], 'FogDiscover is the creative rules\' symbol (one definition)')
surf = (ROOT / 'native/services/markers/surfaces.cpp').read_text()
check('"qualified/markers.game_hidden"' in surf and '"markers/ReplicateHiddenTest"' in surf and
      '"markers/replicate.no_state"' in surf, 'kiln-markers reads the hidden test only behind markers.game_hidden')


def run(exe, h):
    raw = Path(exe).read_bytes()
    sha = hashlib.sha256(raw).hexdigest()
    build = KNOWN.get(sha)
    if not build:
        print(f'map native sigdb: {exe} is not a measured client ({sha[:8]}): skipped')
        return
    print(f'---- client {build} ({sha[:8]})')
    image = Image(exe)
    img = image.img
    md = Cs(CS_ARCH_X86, CS_MODE_64)
    md.detail = True
    funcs = h['pdata'](raw, image)
    doc = {'symbols': {}, 'constants': {}, 'features': {}}
    for d in parts.values():
        for k in ('symbols', 'constants', 'features'):
            doc[k].update(copy.deepcopy(d.get(k, {})))
    found, consts, feats = Resolver(image, copy.deepcopy(doc)).run()
    check(all(feats.get(f) for f in FEATURES), f'{build}: all five map/marker features resolve')
    for name, sym in nat['symbols'].items():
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
    for f in FEATURES:
        q = nat['features'][f]['qualification']
        b = next((b for b in q['builds'] if b['exe_sha256'] == sha), None)
        check(b is not None and b['steam_build'] == build, f'{build}: {f} is qualified for this build')
        for n, v in b.get('constants', {}).items():
            check(consts[n]['value'] == v, f'{build}: {f}\'s measured {n} = {v} is this exe\'s')

    # 2. FogDiscover, its one caller, its probes, the texel scale
    fd = found['rules/client.FogDiscover']['rva']
    fn = h['root_of'](funcs, img, fd)
    check(fn and fn[0] == fd, f'{build}: FogDiscover {fd:#x} is a function start')
    callers = h['calls_to'](image, fd)
    check(len(callers) == 1, f'{build}: FogDiscover has one caller (the fog_of_war system) {[hex(c) for c in callers]}')
    parts_of = h['chunks'](funcs, img, fd)
    for probe in ('@map/FogDiscover.head', '@map/FogDiscover.tile'):
        rx, _, _ = parse(nat['symbols'][probe]['find'][0]['pattern'])
        m = rx.search(img, image.text_va, image.text_va + len(image.text))
        check(m is not None and any(b <= m.start() < e for b, e, _ in parts_of),
              f'{build}: {probe} lies inside FogDiscover (its chunks {[(hex(b), hex(e)) for b, e, _ in parts_of]})')
    sc = found['map/FogTexelScale']['rva']
    val = struct.unpack_from('<f', img, sc)[0]
    sec = next((n for n, (va, vsz) in image.sections.items() if va <= sc < va + vsz), None)
    check(val > 0 and (1 / val) == round(1 / val) and sec == '.rdata',
          f'{build}: map/FogTexelScale = {val} (a texel {1 / val:g} m) in {sec}')
    c = {n: consts[n]['value'] for n in nat['constants']}
    check(c['map/fog.tile_shift'] == 2 * c['map/fog.edge_shift'], f'{build}: a tile is edge x edge bytes')

    # 3. the hidden-marker mid
    site = found['markers/ReplicateHiddenTest']['rva']
    ins = list(md.disasm(img[site:site + 32], site))
    check(ins[0].size == 5 and ins[0].mnemonic == 'mov' and ins[1].mnemonic == 'test' and ins[2].mnemonic == 'je' and
          ins[3].mnemonic == 'cmp' and ins[4].mnemonic == 'je',
          f'{build}: mov rax, [rsp + x] (5 bytes); test; je; cmp byte [rax], 0; je (the hidden test)')
    target = ins[2].address + ins[2].size + c['markers/replicate.no_state']
    check(ins[2].operands[0].imm == target and target == ins[5].address,
          f'{build}: the no-visibility je lands at {target:#x}, the instruction after the hidden je (the redirect)')
    root = h['root_of'](funcs, img, site)[0]
    into = []
    for b, e, _ in h['chunks'](funcs, img, root):
        for i in md.disasm(img[b:e], b):
            if (i.mnemonic.startswith('j') or i.mnemonic == 'call') and i.operands and i.operands[0].type == X86_OP_IMM:
                if site < i.operands[0].imm < site + 5:
                    into.append(hex(i.address))
    check(not into, f'{build}: nothing in the replicate {root:#x} branches into the mid\'s 5 bytes {into}')


    # Worst Map's rebuild entry and dirty-byte contract on each qualified build. No cached game pointer is used.
    rebuild = found['ui/MapRebuildMarkers']['rva']
    check(h['root_of'](funcs, img, rebuild)[0] == rebuild, f'{build}: the marker-layer rebuild is a function entry')
    rx, _, _ = parse(nat['symbols']['@map/MarkerCacheDirty']['find'][0]['pattern'])
    dirty = rx.search(img, rebuild, rebuild + 512).start() # capture-only probes intentionally have no exported RVA
    ins = list(md.disasm(img[dirty:dirty + 32], dirty))
    check(ins[0].mnemonic == 'mov' and ins[0].operands[0].size == 1 and
          ins[0].operands[0].mem.disp == c['map/cache.dirty'] and ins[0].operands[1].imm == c['map/cache.dirty_value'] and
          ins[2].mnemonic == 'cmp' and ins[2].operands[0].size == 1 and
          ins[2].operands[0].mem.disp == c['map/cache.dirty'] and ins[2].operands[1].imm == 0,
          f'{build}: the game sets and tests the same captured dirty byte before rebuilding its cached looks')
    into = []
    for b, e, _ in h['chunks'](funcs, img, rebuild):
        for i in md.disasm(img[b:e], b):
            if (i.mnemonic.startswith('j') or i.mnemonic == 'call') and i.operands and i.operands[0].type == X86_OP_IMM:
                if rebuild < i.operands[0].imm < rebuild + 18:
                    into.append(hex(i.address))
    check(not into, f'{build}: nothing branches into the rebuild hook entry window {into}')
    check(tuple(c[f'markers/visibility.{name}'] for name in ('hidden', 'hint', 'visible', 'completed')) == (0, 1, 2, 3),
          f'{build}: the qualified visibility constants match Worst Map\'s public meanings (no compiled-in runtime ordinals)')


exes = sys.argv[1:] or [p for p in [os.environ.get('KILN_CLIENT_EXE')] +
                        [str(BIN / f'client-{b}/enshrouded.exe') for b in (26430625, 27054636, 27063612, 27093864, 27234833, 27410447)]
                        if p and Path(p).is_file()]
if not exes:
    print(f'map native sigdb: {checks} passed; no client exe, the per-build checks skipped')
    sys.exit(0)
from capstone import CS_ARCH_X86, CS_MODE_64, Cs  # noqa: E402
from capstone.x86 import X86_OP_IMM  # noqa: E402
hs = helpers()
seen = set()
for exe in exes:
    if exe in seen:
        continue
    seen.add(exe)
    run(exe, hs)
print(f'map native sigdb: {checks} passed, 0 failed')
