#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Offline checks of kiln.ui.playerbars' bar edits definitions (sigdb/symbols/client.d/ui-player-bar-edits.json, features
ui.player_bar_edits and ui.player_bar_panel); no game process.

1. The names ui_native_playerbars.cpp reads for the edits are what the features list (the layout's rows: the bar edits need the
   HUD parts' scale layout, the panel alone the scope's node), the gate function the panel's tap uses is declared with the right
   symbol, mode, registers and capability (schema/registry/gameFunctions.json), and the scope names the engine looks for are
   the game's (FNV-1a 64).
2. On client 27234833 (enshrouded.exe 598f0973), when its exe is at hand (KILN_CLIENT_EXE, or the launcher's exe cache; read as a
   file, never run; never the installed game unless it is given): both features resolve; the panel's call site ui/VitalPanelCall is
   at RVA 0xc7a2d4, inside the HUD status pass, with the bytes the engine's reading of its registers rests on (r9 loaded from the
   bundle at the health style, the enable byte 1 stored at [rsp+0x20], the rectangle pointer stored at [rsp+0x30], a 5-byte E8
   call to ui/UiLayerOpen); EMF 0.6.24's two signatures for the same code (Sig::PanelLayerOpen: its pattern matches once, 0x1d
   bytes before the call, and Sig::PlayerVitalBar: once, at 0xc7a1a9, before it in the same function) agree; the scopes vitalBars,
   foodIconParent and buffDebuffParent have their FNV-1a 64 hash as a constant in the game's code, followed by a UiScopeOpen call.
   Only this build has records of these names (the older builds' are made separately): the record of the others is checked to
   have none, so a half-made port is noticed.
"""
import copy
import hashlib
import json
import os
import re
import struct
import sys
from pathlib import Path

sys.dont_write_bytecode = True
root = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(root / 'tools/sigport'))
from peimg import Image  # noqa: E402
from sides import compose  # noqa: E402
from sigdb_check import Resolver, parse  # noqa: E402

checks = 0


def check(ok, text):
    global checks
    checks += 1
    if not ok:
        raise AssertionError(text)
    print('PASS ' + text, flush=True)


def fnv64(s):
    h = 0xcbf29ce484222325
    for b in s.encode():
        h = ((h ^ b) * 0x100000001b3) & 0xffffffffffffffff
    return h


parts = {name: doc for name, doc, _ in compose('client')}
doc = parts['ui-player-bar-edits.json']
bars, panel = doc['features']['ui.player_bar_edits'], doc['features']['ui.player_bar_panel']
code = (root / 'native/core/src/services/ui_native_playerbars.cpp').read_text()
core = (root / 'native/core/src/services/ui_playerbar_edits_core.h').read_text()

# 1. the code reads what the features list
load = code[code.index('bool load_edit_layout('):code.index('void edits_refuse(')]
rows = re.findall(r'\{"(ui/[A-Za-z0-9_.]+)", &l\.[a-z_]+, (true|false)\}', load)
check(len(rows) == 16, 'load_edit_layout reads 16 constants')
all_names = {n for n, only in rows}
panel_names = {n for n, only in rows if only == 'false'}
check(panel_names == {'ui/scope.node'}, 'the panel alone needs only the scope\'s node')
check(all_names <= set(bars['constants']), 'every constant load_edit_layout reads is ui.player_bar_edits\'')
check(all_names | {'ui/pb.style_health', 'ui/pb.style_mana', 'ui/pb.style_stamina', 'ui/pb.bundle'} == set(bars['constants']),
      'ui.player_bar_edits lists the layout and the three styles')
check(set(panel['constants']) == {'ui/pb.style_health', 'ui/pb.bundle', 'ui/scope.node'},
      'ui.player_bar_panel lists the style, the bundle and the scope\'s node')
check({'ui/UiScopeOpen', 'ui/UiScopeClose', 'ui/UiPushTransform', 'ui/UiPopTransform', 'ui/ResourceBar', 'ui/GameUiFrame'} <= set(bars['symbols']),
      'ui.player_bar_edits lists the functions the taps and the calls use')
check({'ui/VitalPanelCall', 'ui/UiLayerOpen', '@ui/UiLayerOpen.entry', 'ui/HudStatus', 'ui/ResourceBar'} <= set(panel['symbols']),
      'ui.player_bar_panel lists the call site, the callee and the status pass')
check('"ui.player_bar_edits"' in code and '"ui.player_bar_panel"' in code, 'ui_native_playerbars.cpp asks for the two rows by their names')

fns = {e['id']: e for e in json.loads((root / 'schema/registry/gameFunctions.json').read_text())['entries']}
f = fns['ui.hudStatus']
tap = f['taps'][0]
check(f['symbol'] == 'ui/HudStatus' and f['side'] == 'client' and f.get('capability') == 'ui.player_bar_panel' and f['modes'] == [],
      'gate function ui.hudStatus: ui/HudStatus, client, capability ui.player_bar_panel, no entry mode')
check(tap['name'] == 'panelTint' and tap['symbol'] == 'ui/VitalPanelCall' and tap['mode'] == 'modify',
      'its tap panelTint modifies at ui/VitalPanelCall')
check({r['reg'] for r in tap['reads']} == {'rsp', 'r8', 'r9'} and [w['reg'] for w in tap['writes']] == ['r9'],
      'the tap reads rsp, r8 and r9 and writes r9 only')
check(doc['sites']['ui/VitalPanelCall']['writes'] == {'r9': ['use: call rel']},
      'the call site\'s contract says r9 is used by the call right behind it')
for fid, cap in (('ui.uiScopeClose', 'ui.game_hud_parts'), ('ui.uiPushTransform', 'ui.game_hud_scale'), ('ui.uiPopTransform', 'ui.game_hud_scale')):
    check(fns[fid].get('capability') == cap, f'{fid} is held by {cap} (the bar edits need that row on too)')
check(fns['ui.resourceBar']['modes'] == ['before', 'after'] and fns['ui.resourceBar']['capability'] == 'ui.player_bars',
      'ui.resourceBar keeps its modes and its row')
hashes = {'vitalBars': 0x84c9725a49c7a817, 'foodIconParent': 0x2a5b66a3f272664c, 'buffDebuffParent': 0xa3a01cb6c9da81b2}
check(all(fnv64(n) == h for n, h in hashes.items()), 'the engine\'s three scope names hash as the game does (FNV-1a 64)')
check(all(f'parts::fnv1a64("{n}")' in core for n in hashes), 'the engine hashes the three names the test knows')

# 2. the records, and the exe of client 27234833
SERVICE = 'ui-player-bar-edits'
NEWEST = 27234833
EXE_CACHE = Path.home() / '.local/state/kiln/exe-cache'
records = {}
for path in sorted((root / 'sigdb/builds/client').glob('*.json')):
    r = json.loads(path.read_text())
    records[r['sha256']] = r
newest = [r for r in records.values() if r['steam_build'] == NEWEST]
check(len(newest) == 1, 'client 27234833 has a record')
rec = newest[0]
svc = rec.get('services', {}).get(SERVICE, {})
check(set(svc.get('features', {})) == {'ui.player_bar_edits', 'ui.player_bar_panel'} and set(svc.get('symbols', {})) == set(doc['symbols']) | {'ui/UiLayerOpen'} and  # ui/UiLayerOpen: captured by the call
      set(svc.get('constants', {})) == set(doc['constants']), 'the 27234833 record lists every name of ' + SERVICE)
check(rec['features'].get('ui.player_bar_edits') is True and rec['features'].get('ui.player_bar_panel') is True,
      'its features ui.player_bar_edits and ui.player_bar_panel are on')
check(int(rec['symbols']['ui/VitalPanelCall'], 16) == 0xc7a2d4 and int(rec['symbols']['ui/UiLayerOpen'], 16) == 0xa43630,
      'its record has the call site at 0xc7a2d4 and the callee at 0xa43630')
others = [r for r in records.values() if r['steam_build'] != NEWEST]
check(all(SERVICE not in r.get('services', {}) and not r['features'].get('ui.player_bar_edits') and not r['features'].get('ui.player_bar_panel')
          for r in others), f'the {len(others)} older records have none of the bar edits yet (their records are made separately)')


def sha256(path):
    h = hashlib.sha256()
    with open(path, 'rb') as fh:
        for chunk in iter(lambda: fh.read(1 << 22), b''):
            h.update(chunk)
    return h.hexdigest()


exe = None
if os.environ.get('KILN_CLIENT_EXE'):
    given = Path(os.environ['KILN_CLIENT_EXE'])
    if given.is_file() and sha256(given) == rec['sha256']:
        exe = given
    elif given.is_file():
        print(f'NOTE {given} is not client {NEWEST}: resolve checks skipped')
else:
    cached = EXE_CACHE / f'{rec["sha256"]}.exe'
    if cached.is_file() and sha256(cached) == rec['sha256']:
        exe = cached
if not exe:
    print(f'ui player bar edits sigdb: {checks} passed; no exe of client {NEWEST} here (set KILN_CLIENT_EXE), resolve checks skipped')
    sys.exit(0)
check(True, f'{exe} is client {NEWEST}')

test_doc = {'symbols': {}, 'constants': {}, 'features': {}}
for d in parts.values():
    for k in ('symbols', 'constants', 'features'):
        test_doc[k].update(copy.deepcopy(d.get(k, {})))
image = Image(exe)
found, consts, feats = Resolver(image, copy.deepcopy(test_doc)).run()
check(feats['ui.player_bar_edits'] and feats['ui.player_bar_panel'], 'both features resolve on 27234833')
for n in doc['symbols']:
    if n.startswith('@'):
        check(found[n]['ok'], f'{n} matches exactly once')
    else:
        check(found[n]['ok'] and found[n]['rva'] == int(rec['symbols'][n], 16), f'{n} at {rec["symbols"][n]}, as its record says')
for n in doc['constants']:
    check(consts[n]['ok'] and consts[n]['value'] == int(rec['constants'][n], 16), f'{n} = {rec["constants"][n]}, as its record says')
check(consts['ui/pb.bundle']['value'] == 0xc8 and consts['ui/pb.style_health']['value'] == 0xe1c8,
      'the call site\'s two displacements are the bundle (0xc8) and health\'s style (0xe1c8): the tint is read where the bars\' styles are')

img = bytes(image.img)


def rel(at):
    return at + 5 + struct.unpack_from('<i', img, at + 1)[0]


site, status, layer_open = found['ui/VitalPanelCall']['rva'], found['ui/HudStatus']['rva'], found['ui/UiLayerOpen']['rva']
check(site == 0xc7a2d4 and status < site < status + 4096, 'the call site is 0xc7a2d4, inside the HUD status pass (ui/HudStatus 0xc79700)')
check(img[site] == 0xE8 and site + 5 + struct.unpack_from('<i', img, site + 1)[0] == layer_open,
      'the site is a 5-byte E8 call whose target is ui/UiLayerOpen (0xa43630)')
w = img[site - 29:site]
check(w[:3] == bytes.fromhex('4c8b88') and struct.unpack_from('<I', w, 3)[0] == 0xc8, 'mov r9, [rax + 0xc8]: the bundle, as r9')
check(w[7:12] == bytes.fromhex('488d4424') + w[11:12] and w[12:17] == bytes.fromhex('4889442428'),
      'lea rax, [rsp + n]; mov [rsp + 0x28], rax: the margins')
check(w[17:22] == bytes.fromhex('c644242001'), 'mov byte [rsp + 0x20], 1: the enable byte, the fifth argument')
check(w[22:25] == bytes.fromhex('4d8b89') and struct.unpack_from('<I', w, 25)[0] == 0xe1c8, 'mov r9, [r9 + 0xe1c8]: health\'s frame colour, the tint')
# the seventh argument and the unused one, in the code before the call (the contract's texts: mov [rsp + 0x30], r12; xor r8d, r8d)
before = img[site - 120:site]
check(bytes.fromhex('4c896424 30'.replace(' ', '')) in before, 'mov [rsp + 0x30], r12 (the rectangle pointer) is in the code before the call')
check(bytes.fromhex('4533c0') in before, 'xor r8d, r8d (the unused argument) is in the code before the call')
check(img[layer_open:layer_open + 18] == bytes.fromhex('4c8bdc53 4881eca0000000 33c0 4889542420'.replace(' ', '')), 'the callee begins with EMF\'s prologue')

# EMF 0.6.24's signatures for the same two places
EMF_PANEL = ('4C 8B 88 C8 00 00 00 48 8D 44 24 40 48 89 44 24 28 C6 44 24 20 01 4D 8B 89 ?? ?? 00 00 E8')
EMF_BARS = ('4C 8D 86 ?? ?? 00 00 48 8D 57 18 48 8D 4C 24 40 E8 ?? ?? ?? ?? 0F 10 00 0F B6 45 F8 3C 04 0F 84 ?? ?? ?? ?? 48 03 C0 0F 11 44 C5 B8 FE 45 F8 45 38 27 75 ?? 4C 8D 86 ?? ?? 00 00 48 8D 97 F0 00 00 00 48 8D 4C 24 40 E8 ?? ?? ?? ?? 0F 10 00 0F B6 45 F8 3C 04 0F 84 ?? ?? ?? ?? 48 03 C0 0F 11 44 C5 B8 FE 45 F8 45 38 26 75 ?? 4C 8D 86 ?? ?? 00 00 48 8D 97 C8 01 00 00 48 8D 4C 24 40 E8')
lo, hi = image.text_va, image.text_va + len(image.text)
for name, pat, want in (('Sig::PanelLayerOpen', EMF_PANEL, 0xc7a2b7), ('Sig::PlayerVitalBar', EMF_BARS, 0xc7a1a9)):
    rx = parse(pat)[0]
    hits = [lo + m.start() for m in rx.finditer(bytes(image.text))]
    check(hits == [want], f'EMF\'s {name} matches once, at {hex(want)} (hits: {[hex(h) for h in hits]})')
check(0xc7a1a9 < site and site - 0xc7a1a9 < 0x200, 'the three bar calls come before the panel call in the same function')
calls = {}  # rva of a call -> its target, from the first bar call to the panel call
for at in range(0xc7a1a9, site + 1):
    if img[at] == 0xE8:
        calls[at] = rel(at)
bar_calls = [at for at, t in calls.items() if t == found['ui/ResourceBar']['rva']]
closes = [at for at, t in calls.items() if t == found['ui/UiScopeClose']['rva']]
opens = [at for at, t in calls.items() if t == layer_open]
check(len(bar_calls) == 3 and bar_calls[-1] < min(closes) and len(closes) == 2,
      f'after the third ResourceBar call the code closes two scopes ({[hex(c) for c in closes]}); which is vitalBars is from EMF notes, not read here')
check(opens == [site], 'no other UiLayerOpen call between the bar calls and the panel call: it is the first layer call after the scopes close')

# the scopes the engine looks for: their hash is a constant in the code, followed by a UiScopeOpen call
OPEN = found['ui/UiScopeOpen']['rva']


def opens_scope(at):
    for off in range(0, 150):
        if img[at + off] != 0xe8:
            continue
        t = rel(at + off)
        if t == OPEN:
            return True
        if lo <= t < hi and any(img[t + k] == 0xe8 and rel(t + k) == OPEN for k in range(0, 64)):
            return True
    return False


for n in hashes:
    sites = [lo + m.start() for m in re.finditer(re.escape(struct.pack('<Q', fnv64(n))), bytes(image.text), re.S)]
    check(sites and any(opens_scope(s + 8) for s in sites), f'"{n}": its FNV-1a 64 hash is a constant in the game\'s code, followed by a UiScopeOpen call')
print(f'ui player bar edits sigdb: {checks} passed')
