#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The storage upgrade's two places on read-only PE images: what container_upgrade.cpp relies on when it refuses or pays.

- the check comes before the recipe is looked up, and its way out is no payment;
- the payment's way out takes the transaction back, the same one the request's frame holds;
- one changed byte turns the feature off."""
import argparse
import copy
import json
from pathlib import Path
import struct
import sys

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parents[4] / "tools/sigport"))
from peimg import Image
from sides import REPO_SYMBOLS, compose
from sigdb_check import Resolver

NEWEST = ('client-27410447', 'server-27410843')


def rel32(raw, at):
    return at + 4 + struct.unpack_from('<i', raw, at)[0]


def run(side, path):
    capabilities = json.loads((REPO_SYMBOLS.parent / 'capabilities/items.json').read_text())
    assert any(h['symbol'] == 'items/InventoryRollback' and h['mode'] == 'steer'
               for h in capabilities['capabilities']['items.container_upgrade']['hooks'])
    image = Image(path)
    parts = {name: doc for name, doc, _ in compose(side)}
    parts[side] = json.loads((REPO_SYMBOLS / (side + '.json')).read_text())
    features = parts['items-upgrade.json']['features']
    symbols = {k: v for doc in parts.values() for k, v in doc.get('symbols', {}).items()}
    need = {k for f in features.values() for k in f['symbols']}
    subset = {k: symbols[k] for k in need if k in symbols}
    while True:  # what a pattern names, a scope starts from or another symbol finds on its way
        more = {}
        for name, s in subset.items():
            for f in s.get('find', []):
                scope = f.get('scope', {}).get('symbol') if isinstance(f.get('scope'), dict) else None
                if scope and scope not in subset:
                    more[scope] = symbols[scope]
        for name in need - set(subset):
            more.update({k: v for k, v in symbols.items() if any('{' + name + ':' in f.get('pattern', '') for f in v.get('find', []))})
        more = {k: v for k, v in more.items() if k not in subset}
        if not more:
            break
        subset.update(more)
    doc = {'symbols': subset, 'features': features,
           'sigs': {k: v for d in parts.values() for k, v in d.get('sigs', {}).items()},
           'constants': {k: v for d in parts.values() for k, v in d.get('constants', {}).items()}}
    found, constants, on = Resolver(image, copy.deepcopy(doc)).run()
    build = path.parent.name
    missing = [s for s in need if not found.get(s, {}).get('ok')]
    print(build, on, 'missing', missing, flush=True)
    if not all(on.values()):
        assert build not in NEWEST, missing
        return
    raw = image.img
    at = lambda k: found[k]['rva']
    check, paid = at('items/UpgradeStorage'), at('items/UpgradePaid')
    refused, back = rel32(raw, check + 4), rel32(raw, paid + 5)
    assert at('gameplay/InventoryActions') < check < paid < min(refused, back), (hex(check), hex(paid), hex(refused), hex(back))
    calls = [i for i in range(back, back + 64) if raw[i] == 0xe8 and rel32(raw, i + 1) == at('items/InventoryRollback')]
    assert len(calls) == 1, hex(back)
    # the way out of the check calls neither end of a transaction: nothing was taken from anybody
    ends = {at('items/InventoryRollback'), at('items/InventoryCommit')}
    assert not [i for i in range(refused, refused + 96) if raw[i] == 0xe8 and rel32(raw, i + 1) in ends], hex(refused)
    assert not [i for i in range(check, paid) if raw[i] == 0xe8 and rel32(raw, i + 1) == at('items/InventoryCommit')]
    for address in (check, paid):
        changed = copy.copy(image)
        changed.img = raw[:address] + bytes([raw[address] ^ 1]) + raw[address + 1:]
        assert not Resolver(changed, copy.deepcopy(doc)).run()[2]['items.container_upgrade']
    print('PASS', build, 'refusal, payment, rollback and altered-byte refusals', flush=True)


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    for side in ('client', 'server'):
        parser.add_argument('--' + side, type=Path, action='append', default=[])
    args = parser.parse_args()
    for side in ('client', 'server'):
        for path in getattr(args, side):
            run(side, path)
