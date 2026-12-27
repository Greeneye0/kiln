#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Offline checks of the place where the game requests a trigger effect (issue 401; sigdb feature ui.pad_triggers.game in
sigdb/symbols/client.d/client-adaptive-triggers.json, game_triggers.cpp); no game process.

1. game_triggers.cpp takes the offset from the feature, and the registry's tap names the same place.
2. With a client exe (KILN_CLIENT_EXES=a:b:c or KILN_CLIENT_EXE; read as a file, never run; never the Steam folder on
   Linux): the feature resolves, the game passes bl and the byte at the offset to a function that only returns, and a
   pattern that no longer matches turns off only this feature.
"""
import copy
import json
import os
import sys
from pathlib import Path

root = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(root / 'tools/sigport'))
from peimg import Image  # noqa: E402
from sigdb_check import Resolver  # noqa: E402
from sides import merged  # noqa: E402

FEATURE, SYSTEM = 'ui.pad_triggers.game', 'triggers/AdaptiveTriggers'
SITE, STRENGTH = 'triggers/AdaptiveTriggersPicked', 'triggers/settings.strength'

doc = merged(str(root / 'sigdb/symbols/client.json'))
feature = doc['features'][FEATURE]
assert feature['symbols'] == [SYSTEM, SITE] and feature['constants'] == [STRENGTH]

code = (root / 'native/services/ui/game_triggers.cpp').read_text(encoding='utf-8')
for name in (FEATURE, STRENGTH):
    assert f'"{name}"' in code, f'game_triggers.cpp does not ask for {name}'
registry = json.loads((root / 'schema/registry/gameFunctions.json').read_text(encoding='utf-8'))
entry = next(e for e in registry['entries'] if e['id'] == 'ui.adaptiveTriggers')
tap, = entry['taps']
assert (entry['symbol'], tap['symbol'], tap['mode']) == (SYSTEM, SITE, 'observe')
assert {r['name']: r['reg'] for r in tap['reads']} == {'effect': 'rbx', 'settings': 'rdi'}

exes = [p for p in os.environ.get('KILN_CLIENT_EXES', '').split(':') if p] or \
    ([os.environ['KILN_CLIENT_EXE']] if os.environ.get('KILN_CLIENT_EXE') else [])
exes = [e for e in exes if '.local/share/Steam' not in e]
if not exes:
    print('game_triggers_sigdb: names gated; no client exe given (KILN_CLIENT_EXES), resolve checks skipped')
    sys.exit(0)

for exe in exes:
    path = Path(exe)
    assert path.is_file(), exe
    image = Image(path)
    syms, consts, feats = Resolver(image, copy.deepcopy(doc)).run()
    assert feats[FEATURE], f'{FEATURE} does not resolve on {exe}'
    site, strength = syms[SITE]['rva'], consts[STRENGTH]['value']
    at = bytes(image.img[site:site + 28])
    # movss xmm3, [rdi + ..]; movzx edx, bl; movzx r8d, byte [rdi + strength]; mov rcx, [rbp + ..]; call
    assert at[8:15] == b'\x0F\xB6\xD3\x44\x0F\xB6\x87' and at[15:19] == strength.to_bytes(4, 'little') and at[23] == 0xE8, \
        f'{exe}: {at.hex(" ")}'
    callee = site + 28 + int.from_bytes(at[24:28], 'little', signed=True)
    assert image.img[callee] in (0xC3, 0xC2), f'{exe}: the game does something with the effect now ({callee:#x})'
    broken = copy.deepcopy(doc)
    find = broken['symbols'][SITE]['find'][0]
    find['pattern'] = find['pattern'].replace('0F B6 D3', '0F B6 D4', 1)
    off = Resolver(image, broken).run()[2]
    assert not off[FEATURE] and all(off[f] == feats[f] for f in feats if f != FEATURE), \
        'a pattern that no longer matches turns off only this feature'
    print(f'game_triggers_sigdb: {path.parent.name}: the place {site:#x}, strength +{strength:#x}')
print('game_triggers_sigdb: ok')
