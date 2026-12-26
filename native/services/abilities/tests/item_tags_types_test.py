#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""kiln#339 (0.2.0-dev.33.17): every field kiln.abilities reads by name for a used item's instance and entity tags
(item_use.h resolve, item_tags.h resolve) is in each game build's reflection, with the size and element size the code
requires, at the offsets the host tests' fake kiln.types use (item_use_test.cpp, item_tags_test.cpp: server 27410843),
and the event type hashes the parser compares are the ones Kiln computes. Read from static copies of the executables
(tools/kfc refl.extract, in memory, nothing cached), never run.

    python3 native/services/abilities/tests/item_tags_types_test.py [--exe <enshrouded.exe or enshrouded_server.exe> ...]

Without --exe: every exe in the shared caches (/mnt/Dongus/kiln-wave/sfi/out/binaries/*/, ~/.local/state/kiln/exe-cache,
synced to the runners as game-exes), one per build; none found: it says so and exits 0 (KILN_REQUIRE_EXES=1: exits 2).
"""
import argparse
import hashlib
import os
import sys
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / 'tools/kfc'))
from kfc.refl import TypeDb, extract  # noqa: E402

K_TYPEDEF, K_STRUCT = 0x11, 0x12

# (type, dotted path, size the code requires, element size of an array field or None, the fixtures' offset or a set of
# offsets the builds use)
AI = 'keen::ecs::ActorInput'
IS = 'keen::ItemSequence'
SO = 'keen::actor::SetActionOportunity'
FIELDS = [
    # item_use.h: the instance (optional per field) and the tags
    (AI, 'triggerContext.usedItem.pide', 4, None, {8 + 0x30 + 12}),
    (AI, 'triggerContext.usedItem.stateMask', 2, None, {8 + 0x30 + 0x10}),
    (AI, 'triggerContext.costItem.pide', 4, None, {8 + 0x1C + 12}),
    (AI, 'triggerContext.costItem.stateMask', 2, None, {8 + 0x1C + 0x10}),
    (AI, 'triggerContext.usedAmmunition.pide', 4, None, {8 + 0x44 + 12}),
    (AI, 'triggerContext.usedAmmunition.stateMask', 2, None, {8 + 0x44 + 0x10}),
    (AI, 'triggerContext.entityTags', 128, 16, {8 + 0xEC}),
    (AI, 'triggerContext', 0x170, None, {8}),
    # item_tags.h: the item
    ('keen::ItemInfo', 'sequences', 8, 236, {0x544, 0x548}),  # 26404334 / 26430253: 0x544; later 0x548
    ('keen::ItemInfo', 'equipment.itemSequencesEntityTag', 16, None, {0x108}),
    (IS, 'sequenceId', 4, None, {0}),
    (IS, 'sequence', 16, None, {4}),
    (IS, 'triggeredBy', 2, None, {0x14}),
    (IS, 'requirements', 2, None, {0x16}),
    (IS, 'requiredSkill', 16, None, {0x18}),
    (IS, 'forbiddenSkill', 16, None, {0x28}),
    (IS, 'specialInteractionType', 1, None, {0x38}),  # optional in item_tags.h: a plain press ranks first
    (IS, 'combinedEntityTags', 8, 16, {0xE4}),
    # item_tags.h: the follow-up search
    ('keen::actor::ActorSequenceResource', 'subSequences', 8, 72, {0x10}),
    ('keen::actor::ActorSubSequenceResource', 'events', 8, None, {0}),
    ('keen::actor::ActorSubSequenceResource', 'triggerRequirements.requiredActorStates', 8, None, {0x20}),
    ('keen::actor::ActorSubSequenceResource', 'triggerRequirements.forbiddenActorStates', 8, None, {0x28}),
    ('keen::ecs::Actor', 'currentAction.playbackContext.unsetStateMask', 8, None, {0xBD8}),
    (SO, 'triggeredBy', 2, None, {0x60}),
    (SO, 'followUp', 16, None, {0xA8}),
]
SIZES = {IS: 236, SO: 216, 'keen::actor::ActorSubSequenceResource': 72}
# the type hashes the code compares or uses as resource keys (item_tags_test.cpp, abilities.cpp kTypeActorSequence)
HASHES = {SO: 0xF6C3E0B8, 'keen::actor::ActorSequenceResource': 0x9FD4A561}

checks = 0


def fnv1a(s):
    h = 0x811C9DC5
    for b in s.encode():
        h = ((h ^ b) * 0x01000193) & 0xFFFFFFFF
    return h


def strip(db, t):
    for _ in range(16):
        if t is None or t['kind'] != K_TYPEDEF:
            return t
        t = db.get(t['inner'])
    return None


def find_field(db, t, name):
    """A struct's field, its base classes included (item_use.h find_field)."""
    for _ in range(8):
        t = strip(db, t)
        if t is None or t['kind'] != K_STRUCT:
            return None
        for f in t.get('fields') or []:
            if f['name'] == name:
                return f
        t = db.get(t['inner']) if t['inner'] else None
    return None


def field_path(db, type_name, path):
    """(offset, the last field's type record) as item_use.h field_path resolves it; None when a part is missing."""
    t = db.get(type_name)
    off = 0
    for part in path.split('.'):
        f = find_field(db, t, part)
        if f is None:
            return None
        off += f['offset']
        t = db.get(f['type'])
    return off, t


def check(cond, what):
    global checks
    checks += 1
    if not cond:
        raise AssertionError(what)


def run(exe):
    db = TypeDb(extract(exe))
    rows = []
    for type_name, path, size, elem, offsets in FIELDS:
        got = field_path(db, type_name, path)
        check(got is not None, f'{exe}: {type_name}.{path} is not in the reflection')
        off, ft = got
        st = strip(db, ft)
        check(st is not None and st['size'] == size, f'{exe}: {type_name}.{path} is {st and st["size"]} bytes, not {size}')
        if elem is not None:
            et = strip(db, db.get(st['inner'])) if st['inner'] else None
            check(et is not None and et['size'] == elem, f'{exe}: {type_name}.{path} elements are {et and et["size"]} bytes, not {elem}')
        check(off in offsets, f'{exe}: {type_name}.{path} at +0x{off:x}, the fixtures use {sorted(hex(o) for o in offsets)}')
        rows.append(f'{path.split(".")[-1]}+0x{off:x}')
    for name, size in SIZES.items():
        t = strip(db, db.get(name))
        check(t is not None and t['size'] == size, f'{exe}: {name} is {t and t["size"]} bytes, not {size}')
    for name, h in HASHES.items():
        t = db.get(name)
        check(t is not None and t['hash'] == h == fnv1a(name), f'{exe}: {name} hash {t and hex(t["hash"])}, Kiln computes {fnv1a(name):#x}')
    seqs = field_path(db, 'keen::ItemInfo', 'sequences')[0]
    label = Path(exe).parent.name if Path(exe).parent.name.startswith(('server-', 'client-')) else Path(exe).stem[:16]
    print(f'item_tags_types_test: {label}: {len(FIELDS)} fields, ItemInfo.sequences +0x{seqs:x}: OK')


def default_exes():
    found = {}
    roots = [Path('/mnt/Dongus/kiln-wave/sfi/out/binaries'), Path.home() / '.local/state/kiln/exe-cache']
    for root in roots:
        if not root.is_dir():
            continue
        for exe in sorted(list(root.glob('*/enshrouded_server.exe')) + list(root.glob('*/enshrouded.exe')) + list(root.glob('*.exe'))):
            h = hashlib.sha256(exe.read_bytes()).hexdigest()
            found.setdefault(h, exe)
    return list(found.values())


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument('--exe', action='append', default=[])
    a = ap.parse_args()
    exes = [Path(e) for e in a.exe] or default_exes()
    if not exes:
        print('item_tags_types_test: SKIP: no game executable here (give --exe, or the shared caches)')
        return 2 if os.environ.get('KILN_REQUIRE_EXES') == '1' else 0
    for exe in exes:
        run(exe)
    print(f'item_tags_types_test: PASS ({len(exes)} executables, {checks} checks)')
    return 0


if __name__ == '__main__':
    sys.exit(main())
