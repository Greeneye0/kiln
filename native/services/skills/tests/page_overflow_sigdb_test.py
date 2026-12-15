#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Static proofs of skills.page_overflow (sigdb/symbols/client.d/skills-page.json, kiln#274) on explicit read-only
client exes; nothing is run and no file is changed.

    python3 -I native/services/skills/tests/page_overflow_sigdb_test.py [client.exe ...]

Without arguments it checks KILN_CLIENT_EXE and the known clients under /mnt/Dongus/kiln-wave/sfi/out/binaries
(26430625, 27054636, 27063612, 27093864, 27234833, 27410447) when present; missing exes are skipped. Per exe:
  1. every pattern in skills-page.json matches exactly once in its scope;
  2. on 27054636, 27063612, 27093864, 27234833 and 27410447 the composed client sigdb resolves skills.page_overflow with all
     symbols and instruction-captured constants (zero fixed offsets); on 26430625 the feature stays off;
  3. every captured offset matches skills-canvas.json and skills.json where they overlap;
  4. skills/TreePageHoverRadius points to 90.0f and the captured inline caps are 256 / 512 / 32 / 8 (sentinel 0xffff);
  5. 27054636, 27063612, 27093864, 27234833 and 27410447 are the feature's qualification, each row's constants this exe's;
  6. with 27093864 (where the hooks were measured) and another qualified build both given: the hooked page functions
     and every function they call are the same instructions on both, relocations aside (canvas_sigdb_test.same_code).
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
sys.path.insert(0, str(Path(__file__).resolve().parent))
from canvas_sigdb_test import fn_bounds, same_code  # noqa: E402

BIN = Path('/mnt/Dongus/kiln-wave/sfi/out/binaries')
KNOWN = {
    '5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77': 26430625,
    '9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c': 27054636,
    '20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d': 27063612,
    '12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33': 27093864,
    '598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6': 27234833,
    '189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478': 27410447,
}
QUALIFIED = (27054636, 27063612, 27093864, 27234833, 27410447)
MEASURED = 27093864  # the build the hooks' behaviour was read on (docs/kiln/services/skills.md, kiln#274)
SEEN = {}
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
        check(not any(b['exe_sha256'] == sha for b in feat['qualification']['builds']),
              f'{build}: skills.page_overflow is not qualified')
        return
    SEEN[build] = (image, found)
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
    q = feat['qualification']
    check(q.get('side') == 'client' and q.get('level') == 'static', f'{build}: the qualification is client, static')
    row = next((b for b in q['builds'] if b['exe_sha256'] == sha), None)
    if build in QUALIFIED:
        check(row is not None and row['steam_build'] == build, f'{build}: skills.page_overflow is qualified for this build')
        check(set(row['constants']) == set(feat['constants']) and all(c[n] == v for n, v in row['constants'].items()),
              f'{build}: the qualification\'s {len(row["constants"])} measured constants are this exe\'s')
    else:
        check(row is None, f'{build}: skills.page_overflow is not qualified (an unknown build)')


def same_page_code(feat, other):
    """6.: the hooked functions and their callees are the same code on MEASURED and another qualified build."""
    (a, fa), (b, fb) = SEEN[MEASURED], SEEN[other]
    bounds = (fn_bounds(a), fn_bounds(b))
    roots = [n for n in feat['symbols'] if not n.startswith('@') and n not in ('ui/UiApp', 'skills/TreePageHoverRadius')]
    pairs = []
    for name in roots:
        why, calls = same_code(a, fa[name]['rva'], b, fb[name]['rva'], bounds)
        check(why is None, f'{name} is the same code on {MEASURED} and {other} ({why or "relocations aside"})')
        pairs += [(name, x, y) for x, y in calls]
    seen = set()
    for name, x, y in pairs:
        if x in seen:
            continue
        seen.add(x)
        why, _ = same_code(a, x, b, y, bounds)
        check(why is None, f'{name}\'s callee {x:#x} / {y:#x} is the same code on {MEASURED} and {other} ({why or "ok"})')
    check(len(seen) > 0, f'the {len(seen)} functions they call are the same code on {MEASURED} and {other}')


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
        print('SKIP page_overflow_sigdb_test: no client exe copies given')
        return 0
    parts = {n: d for n, d, _ in compose('client')}
    doc = {'symbols': {}, 'constants': {}, 'features': {}}
    for d in parts.values():
        for k in ('symbols', 'constants', 'features'):
            doc[k].update(copy.deepcopy(d.get(k, {})))
    for exe in exes:
        one(exe, parts, doc)
    feat = parts['skills-page.json']['features']['skills.page_overflow']
    for other in QUALIFIED:
        if other != MEASURED and MEASURED in SEEN and other in SEEN:
            same_page_code(feat, other)
    print(f'PASS page_overflow_sigdb_test ({checks} checks)')
    return 0


if __name__ == '__main__':
    raise SystemExit(main(sys.argv[1:]))
