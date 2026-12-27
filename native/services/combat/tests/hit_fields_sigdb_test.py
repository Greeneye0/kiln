#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Check kiln.combat's captured hit-record entity fields against explicit static executable copies; never run the game.

Run with --exe for each supported build (no installed-game defaults). Per exe: every entity field of a HitCandidate
that kiln.combat's hit hooks read (target, root target, source, root source, impact id; since 0.2.0-dev.32.16) resolves
from @combat/HitConclusion.entities to its historical value (no fixed fallback), and losing a probe holds exactly the
features that can't do without it: the entities combat.hits, the struck child (@combat/ApplyDamage.part, since mod API
0.2.80) creatures.hit_shapes alone. A hit without it names its target, as before 0.2.80.
"""
import argparse
import copy
import sys
from pathlib import Path
sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / 'tools/sigport'))
from peimg import Image
from sides import merged
from sigdb_check import Resolver

# The values hold_filter.h compiled in before 0.2.0-dev.32.16 (kHitTarget .. kHitImpact) plus combat/hit.part
# (since mod API 0.2.80: original struck child entity saved by applyDamage's ImpactHierarchy propagation path).
EXPECTED = {
    'combat/hit.target': 0x94,
    'combat/hit.part': 0x148,
    'combat/hit.root_target': 0xA0,
    'combat/hit.source': 0xA4,
    'combat/hit.root_source': 0x90,
    'combat/hit.impact': 0xD4,
}
PART = 'combat/hit.part'
# The sigdb features each lost probe must hold, and only these: combat.hits (its hit hooks read the fields; damage
# requests, the hold filter, the shelter's and the villager guard's hit rules run inside them), and hit shapes, whose
# damage factor and name go by the struck child.
HOLDS = {
    '@combat/HitConclusion.entities': {'combat.hits'},
    '@combat/ApplyDamage.part': {'creatures.hit_shapes'},
}


def main():
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument('--exe', type=Path, action='append', required=True)
    args = ap.parse_args()
    checks = 0
    for exe in args.exe:
        side = 'server' if 'server' in exe.name else 'client'
        doc = merged(ROOT / f'sigdb/symbols/{side}.json')
        image = Image(exe)
        syms, consts, feats = Resolver(image, doc).run()
        for name, value in EXPECTED.items():
            got = consts.get(name, {})
            assert got.get('ok') and got['value'] == value, f'{exe.parent.name}: {name}: {got}, expected {value:#x}'
            assert 'value' not in doc['constants'].get(name, {}), f'{name}: fixed fallback, not a capture'
            checks += 2
        # inputs of the feature whose code reads them, of no other feature
        for probe, held in HOLDS.items():
            fields = {PART} if probe == '@combat/ApplyDamage.part' else set(EXPECTED) - {PART}
            readers = {f for f, d in doc['features'].items()
                       if set(d.get('constants', [])) & fields or probe in d.get('symbols', [])}
            assert readers == held, f'{exe.parent.name}: {probe} and its captures are inputs of {sorted(readers)}'
            for f in held:
                assert fields <= set(doc['features'][f]['constants']) and probe in doc['features'][f]['symbols'], (
                    f'{exe.parent.name}: {f} inputs'
                )
            checks += 2

        # Reuse the independently resolved bindings of everything but this capture layer (no whole-exe scans for
        # unchanged anchors), then lose the probe and compare every feature with the same baseline.
        def layered(lost=None):
            changed = copy.deepcopy(doc)
            if lost:
                changed['symbols'][lost]['find'] = [{'pattern': 'DE AD BE EF 11 22 33 44 55 66 77 88'}]
            changed['symbols'] = {n: d for n, d in changed['symbols'].items() if n in HOLDS}
            changed['constants'] = {n: d for n, d in changed['constants'].items() if n in EXPECTED}
            resolver = Resolver(image, changed)
            for n, result in syms.items():
                if n not in HOLDS:
                    resolver.symbols[n] = result
                    resolver.state[n] = 2
            for n, result in consts.items():
                if n not in EXPECTED and result.get('ok'):
                    resolver.const_votes[n] = [(result['value'], 'unchanged baseline')]
            return resolver.run()[2]

        base = layered()
        assert base == feats, f'{exe.parent.name}: the layered baseline differs from the full resolution'
        checks += 1
        for probe, held in HOLDS.items():
            after = layered(probe)
            moved = {n for n in base if after[n] != base[n]}
            want = {n for n in held if n in base}
            assert want, f'{exe.parent.name}: {probe}: no feature needs it'
            if held == {'creatures.hit_shapes'} and not all(base[n] for n in want):
                want = set()  # an older build where hit shapes are off for another reason: nothing moves
            assert all(base[n] for n in want), f'{exe.parent.name}: {probe}: {sorted(want)} not on at baseline'
            assert moved == want, f'{exe.parent.name}: lost {probe} changed {sorted(moved)}, expected {sorted(want)}'
            checks += 1
        print(f'PASS {exe.parent.name}: {len(EXPECTED)} hit entity fields resolved; a lost probe holds '
              f'{ {p: sorted(h) for p, h in HOLDS.items()} }', flush=True)
    print(f'combat hit fields sigdb: {checks} checks passed across {len(args.exe)} static exes')


if __name__ == '__main__':
    main()
