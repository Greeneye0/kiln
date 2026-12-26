#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Check the iterator and copied event on read-only PE images, including the game's commit/rollback branch."""
import argparse
import copy
from pathlib import Path
import struct
import sys

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parents[4] / "tools/sigport"))
from peimg import Image
from sides import compose
from sigdb_check import Resolver


def target(data, call):
    assert data[call] == 0xe8
    return call + 5 + struct.unpack_from('<i', data, call + 1)[0]


def run(side, path):
    image = Image(path)
    parts = {name: doc for name, doc, _ in compose(side)}
    features = parts['items-deposit.json']['features']
    symbols = {k: v for doc in parts.values() for k, v in doc.get('symbols', {}).items()}
    need = {k for f in features.values() for k in f['symbols']}
    need.update(['items/InventoryCommit', 'items/InventoryRollback'])
    subset = {k: symbols[k] for k in need if k in symbols}
    for name in need - set(subset):
        subset.update({k: v for k, v in symbols.items() if any('{' + name + ':' in f.get('pattern', '') for f in v.get('find', []))})
    constants = {k: v for doc in parts.values() for k, v in doc.get('constants', {}).items()}
    doc = {'symbols': subset, 'features': features, 'sigs': {}, 'constants': constants}
    found, _, on = Resolver(image, copy.deepcopy(doc)).run()
    build = path.parent.name
    missing = [s for s in need if not found.get(s, {}).get('ok')]
    print(build, on, 'missing', missing, flush=True)
    if not on['items.deposit']:
        assert build not in ('client-27410447', 'server-27410843')
        return
    at = lambda k: found[k]['rva']
    raw = image.img
    site = at('items/DepositPassSite')
    assert site + 37 == at('items/AreaDepositTriggerSystem.DepositEventsCall')
    assert at('items/DepositIterator') < site < at('items/DepositRecord') < at('items/AreaDepositTriggerSystem.StationPropCall')
    start = at('items/DepositCopy')
    assert target(raw, start + 44) == at('items/AreaDeposit')
    assert target(raw, start + 63) == at('items/InventoryCommit')
    assert target(raw, start + 70) == at('items/InventoryRollback')
    for address in (site, start):
        changed = copy.copy(image)
        changed.img = raw[:address] + bytes([raw[address] ^ 1]) + raw[address + 1:]
        assert not Resolver(changed, copy.deepcopy(doc)).run()[2]['items.deposit']
    print('PASS', build, 'owner, calls, rollback and altered-byte refusals', flush=True)


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    for side in ('client', 'server'):
        parser.add_argument('--' + side, type=Path, action='append', default=[])
    args = parser.parse_args()
    for side in ('client', 'server'):
        for path in getattr(args, side):
            run(side, path)
