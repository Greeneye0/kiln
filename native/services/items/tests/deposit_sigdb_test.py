#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Check the iterator and copied event on read-only PE images, including the game's commit/rollback branch."""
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


def target(data, call):
    assert data[call] == 0xe8
    return call + 5 + struct.unpack_from('<i', data, call + 1)[0]


def run(side, path):
    image = Image(path)
    parts = {name: doc for name, doc, _ in compose(side)}
    parts[side] = json.loads((REPO_SYMBOLS / (side + '.json')).read_text())
    features = parts['items-deposit.json']['features']
    symbols = {k: v for doc in parts.values() for k, v in doc.get('symbols', {}).items()}
    need = {k for f in features.values() for k in f['symbols']}
    need.update(['items/InventoryCommit', 'items/InventoryRollback'])
    subset = {k: symbols[k] for k in need if k in symbols}
    for name in need - set(subset):
        subset.update({k: v for k, v in symbols.items() if any('{' + name + ':' in f.get('pattern', '') for f in v.get('find', []))})
    constants = {k: v for doc in parts.values() for k, v in doc.get('constants', {}).items()}
    sigs = {k: v for doc in parts.values() for k, v in doc.get('sigs', {}).items()}
    doc = {'symbols': subset, 'features': features, 'sigs': sigs, 'constants': constants}
    found, _, on = Resolver(image, copy.deepcopy(doc)).run()
    build = path.parent.name
    missing = [s for s in need if not found.get(s, {}).get('ok')]
    print(build, on, 'missing', missing, flush=True)
    if side == 'client':
        assert on['items.station_use'], missing
        use = found['items/StationUseSite']['rva']
        call = found['players/UseInteraction.UseEventCall']['rva']
        assert use + 18 == call and image.img[call] == 0xe8
        assert image.img[use-29:use-26] in (bytes.fromhex('41 8b ff'), bytes.fromhex('44 89 ff')), image.img[use-40:use].hex()
        assert image.img[call+17:call+20] == bytes.fromhex('49 8b cd'), image.img[call:call+24].hex()
        changed = copy.copy(image)
        raw = image.img
        changed.img = raw[:use] + bytes([raw[use] ^ 1]) + raw[use+1:]
        assert not Resolver(changed, copy.deepcopy(doc)).run()[2]['items.station_use']
        print('PASS', build, 'station target, use call and altered-byte refusal', flush=True)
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
