#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Items received and moves like a pickup (0.2.0-dev.32.11): qualify the sigdb features items.received and
items.move.pickup and items.contents (1.0.0) on static copies of the approved builds (files are only read, never run).

What is checked, per exe: both features resolve from the composed definitions of its side; the captured layout agrees
with itself (the source word follows the operator in the setup and in the transaction, the knowledge queue is copied
the same distance); the commit sends its events through items/CommitEvents and the rollback is its only other caller,
after clearing the pickup bit; the game's slot transfer queues the take-for-move kind and the put-moved kind kiln.items
reads; and changing a load-bearing byte switches the feature off.

    python3 -I received_sigdb_test.py --exe <enshrouded_server.exe> [--exe <enshrouded.exe> ...] [--symbols <sigdb/symbols>]
"""
import argparse
import copy
import struct
import sys
from pathlib import Path
sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / 'tools/sigport'))
from peimg import Image  # noqa: E402
from sides import merged  # noqa: E402
from sigdb_check import Resolver  # noqa: E402

checks = 0
RECEIVED, PICKUP, CONTENTS = 'items.received', 'items.move.pickup', 'items.contents'


def check(ok, text):
    global checks
    checks += 1
    if not ok:
        raise AssertionError(text)
    print('PASS ' + text, flush=True)


def altered(image, at, value):
    out = copy.copy(image)
    b = bytearray(image.img)
    b[at] = value
    out.img = bytes(b)
    return out


def calls(img, start, size):
    """Direct call targets (E8 rel32) in [start, start + size)."""
    out = []
    i = start
    while True:
        i = img.find(b'\xe8', i, start + size)
        if i < 0:
            return out
        out.append((i, i + 5 + struct.unpack_from('<i', img, i + 1)[0]))
        i += 1


def callers(image, target):
    img = image.img
    lo, hi = image.text_va, image.text_va + len(image.text)
    out, i = [], lo
    while True:
        i = img.find(b'\xe8', i, hi - 5)
        if i < 0:
            return out
        if i + 5 + struct.unpack_from('<i', img, i + 1)[0] == target:
            out.append(i)
        i += 1


def writes_kind(img, fn, op_type, kind, size=0x400):
    """fn's body writes `mov byte [reg + op_type], kind` (C6 4x op_type kind)."""
    body = img[fn:fn + size]
    return any(body[i] == 0xC6 and 0x40 <= body[i + 1] <= 0x47 and body[i + 2] == op_type and body[i + 3] == kind
               for i in range(len(body) - 4))


def main():
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument('--exe', action='append', required=True)
    ap.add_argument('--symbols', default=str(ROOT / 'sigdb' / 'symbols'), help='definitions folder (default: the repo\'s)')
    args = ap.parse_args()
    for path in map(Path, args.exe):
        side = 'server' if path.name.lower().startswith('enshrouded_server') else 'client'
        tag = f'{side} {path.parent.name}'
        image = Image(path)
        img = image.img
        doc = merged(Path(args.symbols) / f'{side}.json')
        syms, consts, feats = Resolver(image, doc).run()
        check(feats.get(RECEIVED) is True, f'{tag}: {RECEIVED} resolves')
        check(feats.get(PICKUP) is True, f'{tag}: {PICKUP} resolves')
        c = {k: v['value'] for k, v in consts.items() if v.get('ok')}
        s = {k: v['rva'] for k, v in syms.items() if v.get('ok') and 'rva' in v}
        check(c['items/tx.source'] == c['items/tx.operator'] + 4 and c['items/setup.source'] == c['items/setup.operator'] + 4,
              f'{tag}: the source word follows the operator, in the setup ({c["items/setup.source"]:#x}) and the transaction '
              f'({c["items/tx.source"]:#x})')
        check(c['items/tx.knowledge'] - c['items/setup.knowledge'] == c['items/tx.operator'] - c['items/setup.operator'],
              f'{tag}: the knowledge queue is copied as far as the operator ({c["items/setup.knowledge"]:#x} -> {c["items/tx.knowledge"]:#x})')
        kinds = {c['items/op.put_moved'], c['items/op.take_moved'], c['items/op.take'], 0}
        check(len(kinds) == 4, f'{tag}: the op kinds differ: put 0, put-moved {c["items/op.put_moved"]}, take '
              f'{c["items/op.take"]}, take-moved {c["items/op.take_moved"]}')
        check(c['items/op.stride'] > c['items/op.type'] > c['items/op.amount'] > c['items/op.pide'] > c['items/op.item'],
              f'{tag}: op record: item {c["items/op.item"]:#x} < item entity {c["items/op.pide"]:#x} < amount '
              f'{c["items/op.amount"]:#x} < kind {c["items/op.type"]:#x} < stride {c["items/op.stride"]:#x}')
        commit, events, rollback = s['items/InventoryCommit'], s['items/CommitEvents'], s['items/InventoryRollback']
        sites = callers(image, events)
        check(len(sites) == 2, f'{tag}: items/CommitEvents ({events:#x}) has two callers ({", ".join(hex(x) for x in sites)})')
        in_commit = [x for x in sites if commit <= x < commit + 0x1200]
        in_rollback = [x for x in sites if rollback <= x < rollback + 0x600]
        check(len(in_commit) == 1 and len(in_rollback) == 1, f'{tag}: one call in the commit, one in the rollback')
        r = in_rollback[0]
        clear = bytes([0x41, 0x80, 0xA7]) + struct.pack('<I', c['items/tx.flags']) + bytes([0xFF ^ c['items/tx.pickup']])
        check(img.find(clear, r - 0x20, r) >= 0, f'{tag}: the rollback clears the pickup bit before it sends events')
        transfer = s['items/SlotTransfer']
        level1 = [t for _, t in calls(img, transfer, 0x500)]
        level2 = [t for f in level1 for _, t in calls(img, f, 0x200)]
        check(any(writes_kind(img, f, c['items/op.type'], c['items/op.put_moved']) for f in level1),
              f'{tag}: the slot transfer puts through a function that queues put-moved ({c["items/op.put_moved"]})')
        check(any(writes_kind(img, f, c['items/op.type'], c['items/op.take_moved']) for f in level1 + level2),
              f'{tag}: the slot transfer takes through a function that queues take-for-move ({c["items/op.take_moved"]})')
        # mutations: a capture that no longer agrees with the others switches the features that use it off
        arrivals = img.find(bytes([0x0F, 0xB6, 0x43, c['items/op.type'], 0x3C, c['items/op.put_moved']]), events, events + 0x580)
        pickup = img.find(bytes([0xF6, 0x87]) + struct.pack('<I', c['items/tx.flags']) + bytes([c['items/tx.pickup']]), events,
                          events + 0x580)
        fields = img.find(bytes([0x8B, 0x87]) + struct.pack('<I', c['items/tx.source']) + bytes([0x89, 0x42]), events, events + 0x580)
        check(min(arrivals, pickup, fields) > 0, f'{tag}: the load-bearing sites are where the probes say')
        for at, value, what, off in [(arrivals + 5, c['items/op.put_moved'] + 1, 'the put-moved kind of the arrival test', [RECEIVED]),
                                     (pickup + 17, c['items/op.type'] + 1, 'the op kind offset of the pickup test', [RECEIVED]),
                                     (fields + 2, c['items/tx.source'] + 4, 'the PickupEvent source word', [RECEIVED, PICKUP])]:
            mutated = Resolver(altered(image, at, value), doc).run()[2]
            check(not any(mutated[f] for f in off), f'{tag}: changed {what} at {at:#x}: {", ".join(off)} off')
        # container contents (1.0.0): the op of a stack thrown away, and what hides its count
        check(feats.get(CONTENTS) is True, f'{tag}: {CONTENTS} resolves')
        check(c['items/op.destroy'] not in kinds, f'{tag}: the thrown-away kind {c["items/op.destroy"]} is none of {sorted(kinds)}')
        destroy = s['items/InventoryDestroyStack']
        check(writes_kind(img, destroy, c['items/op.type'], c['items/op.destroy'], 0x180),
              f'{tag}: destroyItemStack ({destroy:#x}) queues it')
        zeroed = img.find(bytes([0x33, 0xC9, 0x66, 0x89, 0x48, c['items/op.amount']]), destroy, destroy + 0x180)
        check(zeroed > 0, f'{tag}: with amount 0, so the count has to be read before the call')
        kind = img.find(bytes([0xC6, 0x40, c['items/op.type'], c['items/op.destroy']]), destroy, destroy + 0x180)
        mutated = Resolver(altered(image, kind + 2, c['items/op.type'] + 1), doc).run()[2]
        check(not mutated[CONTENTS], f'{tag}: another kind offset in destroyItemStack: {CONTENTS} off')
    print(f'items received sigdb: {checks} passed, 0 failed')


if __name__ == '__main__':
    main()
