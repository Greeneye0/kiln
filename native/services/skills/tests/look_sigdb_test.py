#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Static proofs of skills.labels, skills.node_colors, skills.link_colors and skills.tooltip_values
(client.d/skills-look.json, kiln#283, kiln#289) on explicit read-only client exes; nothing is run and no file is changed.

    python3 -I native/services/skills/tests/look_sigdb_test.py [client.exe ...]

Without arguments it checks KILN_CLIENT_EXE and the known clients under /mnt/Dongus/kiln-wave/sfi/out/binaries
(26430625, 27054636, 27063612, 27093864, 27234833, 27410447) when present; missing exes are skipped. Per exe:
  1. every pattern in skills-look.json matches exactly once in its scope;
  2. on 27054636, 27063612, 27093864, 27234833 and 27410447 the composed client sigdb resolves all four features; on 26430625 they stay
     off and are not qualified;
  3. the captured layout is the one the RE notes read (docs/re/game-ui.md, "The SKILLS page's spec labels and node
     colours" and "SKILLS description values"): classHints is a BlobArray (offset, count) at bundle+0xf080, its rows 36
     bytes with direction, colour, distance and isPrimary at +0x1c / +0x14 / +0x20 / +0x10; the four glow pairs (16
     bytes) sit back to back right before it, mage first; the four key colours (8 bytes) right after it; the canvas
     floats are 8000 / 8000 / 0.5; skills/HintTagId is FNV-1a-32 (basis 0x811c9dc5, prime 0x01000193); linkConfigs at
     bundle+0xf248 holds three 80-byte FbUiLinkConfig rows (coreTint +0x18, glowTint +0x40) selected before DrawLinkStyle
     at TreePageLinkStyle; TreePageDescription loads EDX from record+0xc and calls the loca wrapper at
     TreePageDescriptionTag, and the skill argument formatter reads the four level bytes at +0x40..+0x43;
  4. the offsets they share with skills-page.json and skills-shadow.json are the same captures;
  5. 27054636, 27063612, 27093864, 27234833 and 27410447 are each feature's qualification, each row's constants this exe's;
  6. with 27093864 (where the hooks were read) and another qualified build both given: the hooked functions
     (skills/ClassHints, skills/TreePageDrawNodeVisual, skills/TreePageDrawTooltip, skills/TreePageInit,
     skills/TreePageDrawLink, skills/DrawLinkStyle, skills/TreePageDescription including its chained tap body, and the
     skill argument formatter) and skills/HintTagId, and every function they call, are the same instructions on both,
     relocations aside (canvas_sigdb_test.same_code).
"""
import bisect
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
FEATURES = ('skills.labels', 'skills.node_colors', 'skills.link_colors', 'skills.tooltip_values')
QUALIFIED = (27054636, 27063612, 27093864, 27234833, 27410447)
MEASURED = 27093864  # the build the hooked functions were read on (docs/re/game-ui.md, kiln#283)
HOOKED = ('skills/ClassHints', 'skills/TreePageDrawNodeVisual', 'skills/TreePageDrawTooltip', 'skills/HintTagId',
          'skills/TreePageInit', 'skills/TreePageDrawLink', 'skills/DrawLinkStyle', 'skills/TreePageDescription')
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
    own = parts['skills-look.json']
    found, consts, feats = Resolver(image, copy.deepcopy(doc)).run()
    if build == 26430625:
        for f in FEATURES:
            check(not feats.get(f), f'{build}: {f} stays off on the older layout')
            check(not any(b['exe_sha256'] == sha for b in own['features'][f]['qualification']['builds']),
                  f'{build}: {f} is not qualified')
        return
    level_rx, _, _ = parse(own['symbols']['@skills/TreePageDescription.level']['find'][0]['pattern'])
    level_m = level_rx.search(image.img, image.text_va, image.text_va + len(image.text))
    check(level_m is not None, f'{build}: @skills/TreePageDescription.level located in .text')
    SEEN[build] = (image, found, level_m.start())
    for f in FEATURES:
        check(bool(feats.get(f)), f'{build}: {f} resolves')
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

    def c(n):
        return consts[n]['value']
    desc = found['skills/TreePageDescription']['rva']
    lookup = found['skills/TreePageDescriptionTag']['rva']
    check(desc < lookup < desc + 512 and
          image.img[lookup - 12:lookup + 1] == bytes.fromhex('498B5648488D4C24508B520CE8'),
          f'{build}: the tap sees entry in R14 and the description tag in EDX at the lookup call')
    check(tuple(c(n) for n in ('skills/page.rec_max_level', 'skills/ui.rec_level', 'skills/ui.rec_low',
                                'skills/ui.rec_unlocked')) == (64, 65, 66, 67),
          f'{build}: the formatter reads the same four level bytes as the page')
    # TreePageInit builds each pair as (from, to). DrawLink's RSI points to the second inline entry,
    # including the scratch entry used by page_overflow. RDX already holds exactly one style here.
    link = found['skills/TreePageDrawLink']['rva']
    site = found['skills/TreePageLinkStyle']['rva']
    style = found['skills/DrawLinkStyle']['rva']
    check(link < site < link + 0x400 and image.img[site:site + 6] == bytes.fromhex('F30F105810E8')
          and site + 10 + struct.unpack_from('<i', image.img, site + 6)[0] == style,
          f'{build}: style tap is the whole movss before DrawLinkStyle')
    check((c('skills/page.entries'), c('skills/page.entry_size'), c('skills/page.entry_id'),
           c('skills/page.node_cap'), c('skills/page.link_from'), c('skills/page.link_to')) == (128, 80, 0, 256, 4, 8),
          f'{build}: destination is the second entry in the page pair')
    check((c('skills/ui.link_configs'), c('skills/ui.link_size'), c('skills/ui.link_core'), c('skills/ui.link_glow'))
          == (0xf248, 80, 24, 64), f'{build}: three 80-byte styles with core and glow tints')
    for name, d in own['constants'].items():
        if 'value' in d:
            check(c(name) == d['value'], f'{build}: {name} = {d["value"]:#x} (fixed)')
    hints = c('skills/ui.class_hints')
    check(hints == 0xf080 and c('skills/ui.class_hints_count') == hints + 4,
          f'{build}: classHints is a BlobArray (offset, count) at bundle+{hints:#x}')
    check((c('skills/hint.primary'), c('skills/hint.color'), c('skills/hint.direction'), c('skills/hint.distance'),
           c('skills/hint.size')) == (0x10, 0x14, 0x1c, 0x20, 36),
          f'{build}: a hint is 36 bytes: label +0, isPrimary +0x10, colour +0x14, direction +0x1c, distance +0x20')
    glow = [c(f'skills/ui.glow_{k}') for k in ('mage', 'warrior', 'ranger', 'neutral')]
    check(glow == [hints - 0x40 + 0x10 * i for i in range(4)],
          f'{build}: glowColors mage/warrior/ranger/neutral are 16-byte pairs right before classHints ({glow[0]:#x})')
    key = [c(f'skills/ui.key_{k}') for k in ('mage', 'warrior', 'ranger', 'neutral')]
    check(key == [hints + 8 + 8 * i for i in range(4)],
          f'{build}: the four key colours are 8-byte UiColors right after classHints ({key[0]:#x})')
    check(c('skills/ui.ring_radius') > key[-1], f'{build}: centerRingRadius ({c("skills/ui.ring_radius"):#x}) is after them')
    check(c('skills/page.rec_class') == 0x1e, f'{build}: the page record\'s classAlignment is at +0x1e')
    w, h, half = (struct.unpack_from('<f', image.img, found[n]['rva'])[0]
                  for n in ('skills/TreeCanvasW', 'skills/TreeCanvasH', 'skills/TreeCanvasHalf'))
    check((w, h, half) == (8000.0, 8000.0, 0.5), f'{build}: the tree canvas is {w} x {h}, its centre at x {half}')
    tag = found['skills/HintTagId']['rva']
    body = image.img[tag:tag + 0x60]
    check(body.startswith(bytes.fromhex('0FB6014C8BC935C59D1C81')) and bytes.fromhex('93010001') in body,
          f'{build}: skills/HintTagId @ {tag:#x} is FNV-1a-32 (basis 0x811c9dc5, prime 0x01000193)')
    for a in ('skills/page.entry_record', 'skills/page.canvas_centre', 'skills/page.entries',
              'skills/page.rec_max_level', 'skills/ui.rec_level', 'skills/ui.rec_low', 'skills/ui.rec_unlocked'):
        # the resolver refuses a constant whose captures disagree: skills-look.json's agree with skills-page/shadow
        check(consts[a].get('ok') and 'captures agree' in consts[a].get('source', ''),
              f'{build}: {a} ({c(a):#x}): skills-look.json\'s captures agree with shared captures ({consts[a]["source"]})')
    for f in FEATURES:
        feat = own['features'][f]
        q = feat['qualification']
        check(q.get('side') == 'client' and q.get('level') == 'static', f'{build}: {f}\'s qualification is client, static')
        row = next((b for b in q['builds'] if b['exe_sha256'] == sha), None)
        if build in QUALIFIED:
            check(row is not None and row['steam_build'] == build, f'{build}: {f} is qualified for this build')
            check(set(row['constants']) == set(feat['constants']) and all(c(n) == v for n, v in row['constants'].items()),
                  f'{build}: {f}\'s {len(row["constants"])} measured constants are this exe\'s')
        else:
            check(row is None, f'{build}: {f} is not qualified (an unknown build)')


def chunk_of(rows, rva):
    i = bisect.bisect_right([r[0] for r in rows], rva) - 1
    return rows[i] if i >= 0 and rows[i][0] <= rva < rows[i][1] else None


def same_look_code(other):
    """6.: the hooked functions and their callees are the same code on MEASURED and another qualified build."""
    (a, fa, la), (b, fb, lb) = SEEN[MEASURED], SEEN[other]
    bounds = (fn_bounds(a), fn_bounds(b))
    pairs = []
    for name in HOOKED:
        why, calls = same_code(a, fa[name]['rva'], b, fb[name]['rva'], bounds)
        check(why is None, f'{name} is the same code on {MEASURED} and {other} ({why or "relocations aside"})')
        pairs += [(name, x, y) for x, y in calls]
    # TreePageDescription splits its prologue and body across chained .pdata entries: compare the tap body chunk
    # (which holds TreePageDescriptionTag and calls the loca wrapper, verified with its callee) and compare the
    # unhooked skill argument formatter function itself (whose level byte logic we mirror).
    for label, ra, rb, check_callees in (
        ('skills/TreePageDescription.body', fa['skills/TreePageDescriptionTag']['rva'], fb['skills/TreePageDescriptionTag']['rva'], True),
        ('skills/TreePageDescription.formatter', la, lb, False),
    ):
        ca, cb = chunk_of(bounds[0], ra), chunk_of(bounds[1], rb)
        check(ca is not None and cb is not None and ra - ca[0] == rb - cb[0],
              f'{label} shares the same .pdata chunk offset on {MEASURED} and {other}')
        why, calls = same_code(a, ca[0], b, cb[0], bounds)
        check(why is None, f'{label} is the same code on {MEASURED} and {other} ({why or "relocations aside"})')
        if check_callees:
            pairs += [(label, x, y) for x, y in calls]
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
        print('SKIP look_sigdb_test: no client exe copies given')
        return 0
    parts = {n: d for n, d, _ in compose('client')}
    check('skills-look.json' not in {n for n, _, _ in compose('server')}, 'skills-look.json is client-only (client.d)')
    doc = {'symbols': {}, 'constants': {}, 'features': {}}
    for d in parts.values():
        for k in ('symbols', 'constants', 'features'):
            doc[k].update(copy.deepcopy(d.get(k, {})))
    for exe in exes:
        one(exe, parts, doc)
    for other in QUALIFIED:
        if other != MEASURED and MEASURED in SEEN and other in SEEN:
            same_look_code(other)
    print(f'PASS look_sigdb_test ({checks} checks)')
    return 0


if __name__ == '__main__':
    raise SystemExit(main(sys.argv[1:]))
