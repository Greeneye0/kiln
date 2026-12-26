#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Check kiln.combat's captured hit-record entity fields against explicit static executable copies; never run the game.

Run with --exe for each supported build (no installed-game defaults). Per exe: every entity field of a HitCandidate
that kiln.combat's hit hooks read (target, root target, source, root source, impact id; since 0.2.0-dev.32.16) resolves
from @combat/HitConclusion.entities to its historical value (no fixed fallback), the captures are inputs of combat.hits
alone (the hooks that read them), and losing the probe holds exactly the features that read them and nothing else.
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
PROBES = ('@combat/HitConclusion.entities', '@combat/ApplyDamage.part')
# The sigdb features each lost probe must hold, and only these: combat.hits (its hit hooks read the fields; damage
# requests, the hold filter, the shelter's and the villager guard's hit rules run inside them).
HOLDS = {
    '@combat/HitConclusion.entities': {'combat.hits'},
    '@combat/ApplyDamage.part': {'combat.hits'},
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
        readers = {f for f, d in doc['features'].items()
                   if (set(d.get('constants', [])) & set(EXPECTED)) or (set(d.get('symbols', [])) & set(PROBES))}
        assert readers == {'combat.hits'}, f'{exe.parent.name}: the entity captures are inputs of {sorted(readers)}'
        hits = doc['features']['combat.hits']
        assert set(EXPECTED) <= set(hits['constants']) and set(PROBES) <= set(hits['symbols']), (
            f'{exe.parent.name}: combat.hits inputs'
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
            assert want and all(base[n] for n in want), f'{exe.parent.name}: {probe}: {sorted(want)} not on at baseline'
            assert moved == want, f'{exe.parent.name}: lost {probe} changed {sorted(moved)}, expected {sorted(want)}'
            checks += 1
        print(f'PASS {exe.parent.name}: {len(EXPECTED)} hit entity fields resolved; each lost probe holds exactly '
              f'["combat.hits"]', flush=True)
    print(f'combat hit fields sigdb: {checks} checks passed across {len(args.exe)} static exes')


if __name__ == '__main__':
    main()
