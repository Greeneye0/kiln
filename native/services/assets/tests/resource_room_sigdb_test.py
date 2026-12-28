#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Where ResourceInit's settings keep the area for the unpacked resource data and the .kfc's path (sigdb assets/init.area and
assets/init.kfc, feature assets.resource_room). Read as files, never run.

    python3 -I native/services/assets/tests/resource_room_sigdb_test.py [--exe <enshrouded.exe | enshrouded_server.exe>] ...

Checks: hooks.cpp reads both offsets from sigdb after the feature's own check and can still report without the hook; on every exe
given they are 8 and 0x20, the three probes lie inside ResourceInit in the order settings, sums; and a pattern that no longer
captures an offset, or a changed loop of the sums, turns off exactly assets.resource_room.
"""
import argparse
import copy
import hashlib
import re
import sys
from concurrent.futures import ProcessPoolExecutor
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / 'tools/sigport'))
from peimg import Image  # noqa: E402
from sides import merged  # noqa: E402
from sigdb_check import Resolver  # noqa: E402

FEATURE = 'assets.resource_room'
WANT = {'assets/init.area': 8, 'assets/init.kfc': 0x20}
PROBES = ['@assets/ResourceInit.settings', '@assets/ResourceInit.area', '@assets/ResourceInit.unchecked_sum']
checks = 0


def found(image, probe):
    """Every place a probe's pattern matches (?? and {captures} of one byte are free)."""
    rx = b''.join(b'.' if t[0] in '?{' else re.escape(bytes([int(t, 16)])) for t in probe['find'][0]['pattern'].split())
    return [m.start() for m in re.finditer(rx, bytes(image.img), re.S)]


def check(ok, text):
    global checks
    checks += 1
    if not ok:
        raise AssertionError(text)
    print('PASS ' + text, flush=True)


def features_of(exe, doc):
    return Resolver(Image(exe), doc).run()[2]


def main():
    args = argparse.ArgumentParser(description=__doc__)
    args.add_argument('--exe', action='append', default=[])
    exes = args.parse_args().exe

    src = (ROOT / 'native/services/assets/hooks.cpp').read_text()
    body = src[src.index('bool install_resource_hooks('):]
    body = body[:body.index('\n}\n')]
    at = [body.index(f'feat("{FEATURE}")')] + [body.index(f'cst("{n}"') for n in WANT]
    check(at[0] == min(at) and max(at) < body.index('resourceInit::before<'),
          'install_resource_hooks asks the feature, then both offsets, then hooks')
    check('check_resource_room(0)' in body[:body.index('return false;')] and
          re.search(r'if \(!ok \|\| !subs\(\).init_before\) check_resource_room\(0\)', body),
          'missing resource signatures or failed hooks still report the default file without settings')

    docs = {side: merged(str(ROOT / f'sigdb/symbols/{side}.json')) for side in ('server', 'client')}
    for side, doc in docs.items():
        for name in WANT:
            users = sorted(n for n, f in doc['features'].items() if name in f.get('constants', []))
            check(users == [FEATURE], f'{side}: {name} is an input of {FEATURE} alone ({users})')

    lost_done = set()
    for exe in exes:
        sha = hashlib.sha256(Path(exe).read_bytes()).hexdigest()
        side = 'client' if (ROOT / f'sigdb/builds/client/{sha}.json').exists() else 'server'
        check((ROOT / f'sigdb/builds/{side}/{sha}.json').exists(), f'{exe} has a build record ({side} {sha[:8]})')
        image, doc = Image(exe), docs[side]
        symbols, consts, features = Resolver(image, doc).run()
        tag = f'{side} {sha[:8]}'
        check(features.get(FEATURE) and all(consts[n]['ok'] and consts[n]['value'] == v for n, v in WANT.items()),
              f'{tag}: {FEATURE} on, area {WANT["assets/init.area"]:#x}, path {WANT["assets/init.kfc"]:#x}')
        init = symbols['assets/ResourceInit']['rva']
        hits = [found(image, doc['symbols'][p]) for p in PROBES]
        check(all(len(h) == 1 for h in hits), f'{tag}: each probe matches one place')
        places = [h[0] - init for h in hits]
        check(0 <= places[0] < 0x400 and 0 <= places[1] < 0x400 and max(places[:2]) < places[2] < 0x800,
              f'{tag}: the probes lie in ResourceInit, the sums after the settings ({[hex(p) for p in places]})')
        if side in lost_done:
            continue
        lost_done.add(side)
        cuts = []
        for probe, old, new in ((PROBES[0], '{assets/init.kfc:d8}', '20'), (PROBES[1], '{assets/init.area:d8}', '08'), (PROBES[2], None, ' '.join(['CC'] * 16))):
            cut = copy.deepcopy(doc)
            for f in cut['symbols'][probe]['find']:
                f['pattern'] = f['pattern'].replace(old, new) if old else new
            cuts.append(cut)
        with ProcessPoolExecutor(len(cuts)) as pool:  # each run resolves the whole build
            for probe, lost in zip(PROBES, pool.map(features_of, [exe] * len(cuts), cuts)):
                diff = sorted(n for n in features if features[n] != lost.get(n))
                check(diff == [FEATURE], f'{tag}: without {probe} exactly {FEATURE} goes off ({diff})')
    print(f'assets resource_room sigdb: {checks} checks passed ({len(exes)} exe(s))')


if __name__ == '__main__':
    main()
