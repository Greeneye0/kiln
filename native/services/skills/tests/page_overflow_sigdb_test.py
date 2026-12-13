#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Static proofs of skills.page_overflow (sigdb/symbols/client.d/skills-page.json, kiln#274) on explicit read-only
client exes; nothing is run and no file is changed.

    python3 -I native/services/skills/tests/page_overflow_sigdb_test.py [client.exe ...]

Without arguments it checks KILN_CLIENT_EXE and the known clients under /mnt/Dongus/kiln-wave/sfi/out/binaries
(26430625, 27054636, 27063612, 27093864, 27234833) when present; missing exes are skipped. Per exe:
  1. every pattern in skills-page.json matches exactly once in its scope;
  2. on 27054636, 27063612, 27093864 and 27234833 the composed client sigdb resolves skills.page_overflow with all
     symbols and instruction-captured constants (zero fixed offsets); on 26430625 the feature stays off;
  3. every captured offset matches skills-canvas.json and skills.json where they overlap;
  4. skills/TreePageHoverRadius points to 90.0f and the captured inline caps are 256 / 512 / 32 / 8 (sentinel 0xffff).
"""
import copy
import hashlib
import os
import struct
import sys
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / 'tools/sigport'))
from peimg import Image  # noqa: E402
from sides import compose  # noqa: E402
from sigdb_check import Resolver, parse  # noqa: E402

BIN = Path('/mnt/Dongus/kiln-wave/sfi/out/binaries')
KNOWN = {
    '5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77': 26430625,
    '9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c': 27054636,
    '20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d': 27063612,
    '12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33': 27093864,
    '598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6': 27234833,
}
checks = 0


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


def one(exe, parts, doc):
    raw = Path(exe).read_bytes()
    sha = hashlib.sha256(raw).hexdigest()
    build = KNOWN.get(sha)
    print(f'---- client {build} ({sha[:8]})')
    image = Image(exe)
    own = parts['skills-page.json']
    feat = own['features']['skills.page_overflow']
    found, consts, feats = Resolver(image, copy.deepcopy(doc)).run()
    if build == 26430625:
        check(not feats.get('skills.page_overflow'), f'{build}: skills.page_overflow stays off on older layout')
        return
    check(bool(feats.get('skills.page_overflow')), f'{build}: skills.page_overflow resolves')
    for name, d in own['constants'].items():
        check('value' not in d, f'{build}: {name} is captured from instructions (no fixed value)')
    for name, sym in own['symbols'].items():
        for idx, st in enumerate(sym['find']):
            scope = st.get('scope')
            if scope:
                base = found[scope['symbol']]['rva']
                lo, hi = base, base + scope['size']
            else:
                lo = hi = None
            n = hits(image, st['pattern'], lo, hi)
            check(n == 1, f'{build}: {name}[{idx}] matches once ({n})')
    c = {n: consts[n]['value'] for n in feat['constants']}
    check(c['skills/tree.state_size'] == 0x5e08, f'{build}: state_size == 0x5e08')
    check(c['skills/page.node_cap'] == 256 and c['skills/page.link_cap'] == 512 and
          c['skills/page.root_cap'] == 32 and c['skills/page.neighbor_cap'] == 8 and
          c['skills/page.none_index'] == 0xffff,
          f'{build}: inline caps 256/512/32/8 and sentinel 0xffff')
    check(c['skills/page.link_from'] == 4 and c['skills/page.link_to'] == 8 and c['skills/page.link_stride'] == 16,
          f'{build}: SkillTreeLink offsets 4/8 stride 16')
    # Cross-check against skills-canvas.json and skills.json captures on the same binary.
    pairs = [
        ('skills/page.entries', 'skills/tree.entries'),
        ('skills/page.entry_size', 'skills/tree.entry_size'),
        ('skills/page.node_count', 'skills/tree.count'),
        ('skills/page.entry_record', 'skills/tree.entry_node'),
        ('skills/page.canvas', 'skills/tree.canvas'),
        ('skills/page.canvas_zoom', 'skills/canvas.zoom'),
        ('skills/page.canvas_centre', 'skills/canvas.centre'),
        ('skills/page.rec_type', 'skills/node.type'),
        ('skills/page.rec_pos', 'skills/node.position'),
        ('skills/page.map_cap', 'skills/ui.map_cap'),
        ('skills/page.map_values', 'skills/ui.map_values'),
        ('skills/page.rec_size', 'skills/ui.record_size'),
        ('skills/page.rec_level', 'skills/ui.rec_level'),
        ('skills/page.rec_unlocked', 'skills/ui.rec_unlocked'),
    ]
    for a, b in pairs:
        if b in consts and consts[b].get('ok'):
            check(c[a] == consts[b]['value'], f'{build}: {a} ({c[a]:#x}) == {b} ({consts[b]["value"]:#x})')
    hr = found['skills/TreePageHoverRadius']['rva']
    radius = struct.unpack_from('<f', image.img, hr)[0]
    check(radius == 90.0, f'{build}: HoverRadius @ {hr:#x} == 90.0 ({radius})')


def main(argv):
    exes = [Path(a) for a in argv]
    if not exes:
        env = os.environ.get('KILN_CLIENT_EXE')
        if env:
            exes.append(Path(env))
        for b in (26430625, 27054636, 27063612, 27093864, 27234833):
            p = BIN / f'client-{b}' / 'enshrouded.exe'
            if p.is_file() and p not in exes:
                exes.append(p)
    exes = [p for p in exes if p.is_file()]
    if not exes:
        print('SKIP page_overflow_sigdb_test: no client exe copies given')
        return 0
    parts = {n: d for n, d, _ in compose('client')}
    doc = {'symbols': {}, 'constants': {}, 'features': {}}
    for d in parts.values():
        for k in ('symbols', 'constants', 'features'):
            doc[k].update(copy.deepcopy(d.get(k, {})))
    for exe in exes:
        one(exe, parts, doc)
    print(f'PASS page_overflow_sigdb_test ({checks} checks)')
    return 0


if __name__ == '__main__':
    raise SystemExit(main(sys.argv[1:]))
