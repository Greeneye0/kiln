#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""kiln.items loot's sigdb rows (items-loot.json) on read-only copies of the client and dedicated server, never run.

On each build: items/AreaLootBoxSite is right after "movss xmm5, [rip]" (the search box's half extent);
items/AreaLootRadiusSite is right after the loads of xmm13 (usual radius) and xmm14 (small radius);
items/AreaLootPullSite is the jbe after "comiss xmm12, xmm7" that sends a drop flying instead of taking it at once;
items/AreaLootSystem.LootSearchCall and items/LootAction.SourceInventoryCall are calls; all lie inside their function;
and a changed byte at a site turns its feature off.

usage: loot_sigdb_test.py [--client <exe>]... [--server <exe>]..."""
import argparse
import copy
from pathlib import Path
import struct
import sys
sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / 'tools/sigport'))
from peimg import Image  # noqa: E402
from sides import compose  # noqa: E402
from sigdb_check import Resolver  # noqa: E402

checks = 0
FEATURES = ('items.loot.reach', 'items.loot.instant', 'items.loot.filter', 'items.loot.knowledge', 'items.loot.key')
# the builds every feature must resolve on: the newest; an older one reports which features are off there
NEWEST = ('client-27410447', 'server-27410843')


def check(ok, text):
    global checks
    checks += 1
    if not ok:
        raise AssertionError(text)
    print('PASS ' + text, flush=True)


def doc_for(side):
    parts = {name: doc for name, doc, _ in compose(side)}
    features = {n: copy.deepcopy(parts['items-loot.json']['features'][n]) for n in FEATURES}
    needed = {s for f in features.values() for s in f['symbols']}
    symbols, constants, sigs = {}, {}, {}
    for doc in parts.values():
        constants.update(copy.deepcopy(doc.get('constants', {})))
        sigs.update(copy.deepcopy(doc.get('sigs', {})))
        for k, v in doc.get('symbols', {}).items():
            symbols[k] = copy.deepcopy(v)
    # everything a needed row refers to (scopes and rel32 captures name other symbols)
    todo, taken = list(needed), {}
    while todo:
        name = todo.pop()
        if name in taken or name not in symbols:
            continue
        taken[name] = symbols[name]
        for find in symbols[name].get('find', []):
            if 'scope' in find:
                todo.append(find['scope']['symbol'])
    # a symbol no row of its own finds is found by a capture in another row: keep every row that captures it
    missing = [n for n in needed if n not in taken]
    for name in missing:
        for other, v in symbols.items():
            if any('{' + name + ':' in f.get('pattern', '') for f in v.get('find', [])):
                taken[other] = v
    return {'symbols': taken, 'constants': constants, 'sigs': sigs, 'features': features}


def altered(image, at):
    other = copy.copy(image)
    b = bytearray(image.img)
    b[at] ^= 0x01
    other.img = bytes(b)
    return other


def main():
    args = argparse.ArgumentParser(description=__doc__)
    args.add_argument('--client', action='append', default=[], type=Path)
    args.add_argument('--server', action='append', default=[], type=Path)
    args = args.parse_args()
    exes = [('server', p) for p in args.server] + [('client', p) for p in args.client]
    if not exes:
        raise SystemExit('give at least one exe')
    for side, path in exes:
        image = Image(path)
        doc = doc_for(side)
        found, consts, features = Resolver(image, doc).run()
        build = path.parent.name if path.parent.name.startswith(side) else path.stem
        if build not in NEWEST:
            off = [n for n in FEATURES if not features[n]]
            print(f'INFO {side} {build}: off here: {off or "nothing"}', flush=True)
            if off:
                continue
        for name in FEATURES:
            missing = [s for s in doc['features'][name]['symbols'] if not found.get(s, {}).get('ok')]
            check(features[name], f'{side} {build}: {name} resolves (missing {missing})')
        check(consts['items/loot.ctx_knowledge']['value'] % 8 == 0, f'{side} {build}: the knowledge handle is a context slot')
        raw = image.img
        system = found['items/AreaLootSystem']['rva']
        ask = found['items/AreaLootInput']['rva']
        slot = consts['items/loot.ctx_input']['value']
        check(system < ask < system + 3709 and 0 < slot < 0x4000 and slot % 8 == 0 and
              struct.unpack_from('<I', raw, ask + 24)[0] == slot, f'{side} {build}: loot input at {slot:#x}')
        target = ask + 35 + struct.unpack_from('<i', raw, ask + 31)[0]
        if raw[target] == 0xe9:
            target += 5 + struct.unpack_from('<i', raw, target + 1)[0]
        check(raw[ask + 29] == 8 and target == found['players/ButtonHeld']['rva'],
              f'{side} {build}: the loot pass asks players.buttonHeld about AreaLoot')
        changed = Resolver(altered(image, ask + 28), doc).run()[2]
        check(not changed['items.loot.key'] and changed['items.loot.filter'],
              f'{side}: missing key site keeps the filter and its fallback')
        box, radius, pull = (found[n]['rva'] for n in ('items/AreaLootBoxSite', 'items/AreaLootRadiusSite',
                                                       'items/AreaLootPullSite'))
        for n, at in (('box', box), ('radius', radius), ('pull', pull),
                      ('search', found['items/AreaLootSystem.LootSearchCall']['rva'])):
            check(system < at < system + 3709, f'{side}: the {n} site lies inside items/AreaLootSystem')
        check(raw[box - 8:box - 4] == bytes.fromhex('f30f102d') and raw[box:box + 3] == bytes.fromhex('0f57c9'),
              f'{side}: the box site follows movss xmm5, [rip]')
        check(raw[radius - 27:radius - 22] == bytes.fromhex('f3440f102d') and
              raw[radius - 9:radius - 4] == bytes.fromhex('f3440f1035') and
              raw[radius:radius + 5] == bytes.fromhex('440f29bc24'),
              f'{side}: the radius site follows the loads of xmm13 and xmm14')
        check(raw[pull - 4:pull] == bytes.fromhex('440f2fe7') and raw[pull:pull + 2] == bytes.fromhex('0f86'),
              f'{side}: the pull site is the jbe after comiss xmm12, xmm7')
        # the constants the game loads there, printed so a reviewer can compare builds
        for n, at, length in (('box half extent', box - 8, 8), ('usual radius', radius - 27, 9), ('small radius', radius - 9, 9)):
            target = at + length + struct.unpack_from('<i', raw, at + length - 4)[0]
            value = struct.unpack_from('<f', raw, target)[0]
            check(0.5 <= value <= 200.0, f'{side}: {n} is {value:g} m')
        for name, where in (('items.loot.reach', box + 1), ('items.loot.reach', radius + 1), ('items.loot.instant', pull + 1)):
            check(not Resolver(altered(image, where), doc).run()[2][name], f'{side}: a changed byte at {where:#x} turns {name} off')
    print(f'loot sigdb: {checks} passed, 0 failed')


if __name__ == '__main__':
    main()
