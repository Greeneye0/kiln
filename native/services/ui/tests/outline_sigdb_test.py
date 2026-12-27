#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Offline checks of the outlines' colours and living copies (features ui.world_outline.colors and
ui.world_outline.copies in sigdb/symbols/client.d/outline.json, outline.cpp); no game process.

On every static client copy there is (KILN_CLIENT_EXE, KILN_CLIENT_NEW_EXE and the wave's copies; read as files, never
run): both features resolve, each palette function's tap sits between Group2's conversion and the load of Group3's
colour, on one whole eight-byte store, and the four palette entries follow each other.
"""
import os
import sys
from pathlib import Path

sys.dont_write_bytecode = True
root = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(root / 'tools/sigport'))
from peimg import Image  # noqa: E402
from sides import compose  # noqa: E402
from sigdb_check import Resolver  # noqa: E402

checks = 0


def check(ok, text):
    global checks
    checks += 1
    if not ok:
        raise AssertionError(text)


docs = {name: d for name, d, _ in compose('client')}
outline = docs['outline.json']
code = (root / 'native/services/ui/outline.cpp').read_text()
for feature, names in (('ui.world_outline.colors', ('outline/pal.group3', 'outline/pal.group4')),
                       ('ui.world_outline.copies', ('outline/inst.binding', 'visuals/model.guid'))):
    gated = set(outline['features'][feature]['constants'])
    for name in names:
        check(f'"{name}"' in code and name in gated, f'outline.cpp reads {name}, gated by {feature}')

# what the two features need lives in four files
doc = {'symbols': {}, 'constants': {}, 'features': {}}
for name in ('outline.json', 'body-places.json', 'visual-attachments.json', 'render-instances.json', 'character-body-render.json'):
    for section in doc:
        doc[section].update(docs.get(name, {}).get(section, {}))

exes = [Path(p) for p in (os.environ.get('KILN_CLIENT_EXE'), os.environ.get('KILN_CLIENT_NEW_EXE')) if p]
exes += [p for exe in list(exes) for p in sorted(exe.parent.parent.glob('client-*/enshrouded.exe'))]  # older builds kept beside it
exes = [p for p in dict.fromkeys(exes) if p.is_file()]
if not exes:
    print(f'outline sigdb: {checks} passed; no client exe (set KILN_CLIENT_EXE to a static copy), resolve checks skipped')
    sys.exit(0)

for exe in exes:
    image, where = Image(exe), exe.parent.name
    found, consts, feats = Resolver(image, doc).run()
    for feature in ('ui.world_outline', 'ui.world_outline.colors', 'ui.world_outline.copies'):
        check(feats[feature], f'{feature} resolves on {where}')
    first = consts['outline/pal.group1']['value']
    check([consts[f'outline/pal.group{k}']['value'] - first for k in (2, 3, 4)] == [4, 8, 12], f'four palette entries in a row on {where}')
    for fn in ('Palette0', 'Palette1'):
        at, call = found[f'outline/{fn}.Entries']['rva'], found[f'outline/{fn}.Group2']['rva']
        store = bytes(image.img[at:at + 4])
        check(call + 5 <= at < call + 64, f"{fn}: the tap follows Group2's call on {where}")
        check(store == bytes.fromhex('f30f1185'), f'{fn}: the tap sits on one whole store on {where}')
        load = bytes([0x8B, 0x53, consts['outline/pal.group3']['value'], 0xE8])
        check(load in bytes(image.img[at + 8:at + 128]), f"{fn}: Group3's colour is loaded after it on {where}")

print(f'outline sigdb: {checks} checks PASSED on {len(exes)} client copies')
