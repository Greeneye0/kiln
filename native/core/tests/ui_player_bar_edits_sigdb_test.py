#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Offline checks of kiln.ui.playerbars' bar edits definitions (sigdb/symbols/client.d/ui-player-bar-edits.json, features
ui.player_bar_edits and ui.player_bar_panel); no game process.

1. The names ui_native_playerbars.cpp reads for the edits are what the features list (the layout's rows: the bar edits need the
   HUD parts' scale layout, the panel alone the scope's node), the gate function the panel's tap uses is declared with the right
   symbol, mode, registers and capability (schema/registry/gameFunctions.json), and the scope names the engine looks for are
   the game's (FNV-1a 64).
2. Every client build record (sigdb/builds/client) lists all names of ui-player-bar-edits and enables both features. On every
   client exe at hand (KILN_CLIENT_EXE, /mnt/Dongus/kiln-wave/sfi/out/binaries/client-<build>/enshrouded.exe, or the launcher's
   exe cache; read as files, never run; never the installed game unless explicitly given): both features resolve to what the
   record says; ui/VitalPanelCall is inside ui/HudStatus with the bytes the engine's reading of its registers rests on (r9 loaded
   from the bundle at the health style, enable byte 1 stored at [rsp+0x20], rectangle pointer stored at [rsp+0x30], a 5-byte E8
   call to ui/UiLayerOpen); EMF 0.6.24's Sig::PanelLayerOpen and Sig::PlayerVitalBar each match once; after the third ResourceBar
   call the code closes two scopes and makes exactly one UiLayerOpen call (ui/VitalPanelCall); and the scopes vitalBars,
   foodIconParent and buffDebuffParent each have their FNV-1a 64 hash as a constant in the game's code, followed by a UiScopeOpen
   call. Known pinned addresses on clients 27234833 and Hotfix 9 27410447 are checked explicitly.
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

# 2. every client build record, and every client exe at hand
SERVICE = 'ui-player-bar-edits'
PINNED = {
    27234833: (0xc7a2d4, 0xa43630),
    27410447: (0xc7a3a4, 0xa43700),  # Hotfix 9
}
BINARIES = Path('/mnt/Dongus/kiln-wave/sfi/out/binaries')
EXE_CACHE = Path.home() / '.local/state/kiln/exe-cache'

records = {}
for path in sorted((root / 'sigdb/builds/client').glob('*.json')):
    r = json.loads(path.read_text())
    records[r['sha256']] = r
check(len({r['steam_build'] for r in records.values()}) == len(records) >= 7, f'{len(records)} client build records')
by_build = {r['steam_build']: r for r in records.values()}
for sb, (want_site, want_callee) in sorted(PINNED.items()):
    check(sb in by_build, f'client {sb} has a record')
    r = by_build[sb]
    check(int(r['symbols']['ui/VitalPanelCall'], 16) == want_site and int(r['symbols']['ui/UiLayerOpen'], 16) == want_callee,
          f'client {sb} record has VitalPanelCall {hex(want_site)} and UiLayerOpen {hex(want_callee)}')
for r in sorted(records.values(), key=lambda x: x['steam_build']):
    b = r['steam_build']
    svc = r.get('services', {}).get(SERVICE, {})
    check(set(svc.get('features', {})) == {'ui.player_bar_edits', 'ui.player_bar_panel'} and
          set(svc.get('symbols', {})) == set(doc['symbols']) | {'ui/UiLayerOpen'} and
          set(svc.get('constants', {})) == set(doc['constants']),
          f'the {b} record lists every name of {SERVICE}')
    check(r['features'].get('ui.player_bar_edits') is True and r['features'].get('ui.player_bar_panel') is True,
          f'{b}: features ui.player_bar_edits and ui.player_bar_panel are on')


def sha256(path):
    h = hashlib.sha256()
    with open(path, 'rb') as fh:
        for chunk in iter(lambda: fh.read(1 << 22), b''):
            h.update(chunk)
    return h.hexdigest()


exes = {}
if os.environ.get('KILN_CLIENT_EXE'):
    given = Path(os.environ['KILN_CLIENT_EXE'])
    if given.is_file():
        exes[sha256(given)] = given
else:
    for sha, r in records.items():
        for cand in (BINARIES / f'client-{r["steam_build"]}/enshrouded.exe', EXE_CACHE / f'{sha}.exe'):
            if cand.is_file():
                check(sha256(cand) == sha, f'{cand} is client {r["steam_build"]}')
                exes[sha] = cand
                break

unknown = [str(p) for sha, p in exes.items() if sha not in records]
check(not unknown, f'every exe given is a build Kiln has a record of ({unknown})')
missing = sorted(r['steam_build'] for sha, r in records.items() if sha not in exes)
if not exes:
    print(f'ui player bar edits sigdb: {checks} passed; no client exe here (set KILN_CLIENT_EXE), resolve checks skipped')
    sys.exit(0)

test_doc = {'symbols': {}, 'constants': {}, 'features': {}}
for d in parts.values():
    for k in ('symbols', 'constants', 'features'):
        test_doc[k].update(copy.deepcopy(d.get(k, {})))

EMF_PANEL = '4C 8B 88 C8 00 00 00 48 8D 44 24 40 48 89 44 24 28 C6 44 24 20 01 4D 8B 89 ?? ?? 00 00 E8'
EMF_BARS = ('4C 8D 86 ?? ?? 00 00 48 8D 57 18 48 8D 4C 24 40 E8 ?? ?? ?? ?? 0F 10 00 0F B6 45 F8 3C 04 0F 84 ?? ?? ?? ?? '
            '48 03 C0 0F 11 44 C5 B8 FE 45 F8 45 38 27 75 ?? 4C 8D 86 ?? ?? 00 00 48 8D 97 F0 00 00 00 48 8D 4C 24 40 E8 ?? ?? ?? ?? '
            '0F 10 00 0F B6 45 F8 3C 04 0F 84 ?? ?? ?? ?? 48 03 C0 0F 11 44 C5 B8 FE 45 F8 45 38 26 75 ?? 4C 8D 86 ?? ?? 00 00 '
            '48 8D 97 C8 01 00 00 48 8D 4C 24 40 E8')
rx_panel = parse(EMF_PANEL)[0]
rx_bars = parse(EMF_BARS)[0]

for sha, exe in sorted(exes.items(), key=lambda e: records[e[0]]['steam_build']):
    rec = records[sha]
    b = rec['steam_build']
    image = Image(exe)
    found, consts, feats = Resolver(image, copy.deepcopy(test_doc)).run()
    check(feats['ui.player_bar_edits'] and feats['ui.player_bar_panel'], f'{b}: both features resolve')
    for n in set(doc['symbols']) | {'ui/UiLayerOpen'}:
        if n.startswith('@'):
            check(found[n]['ok'], f'{b}: {n} matches exactly once')
        else:
            check(found[n]['ok'] and found[n]['rva'] == int(rec['symbols'][n], 16),
                  f'{b}: {n} at {rec["symbols"][n]}, as its record says')
    for n in doc['constants']:
        check(consts[n]['ok'] and consts[n]['value'] == int(rec['constants'][n], 16),
              f'{b}: {n} = {rec["constants"][n]}, as its record says')
    bundle_off = consts['ui/pb.bundle']['value']
    health_style = consts['ui/pb.style_health']['value']
    check(bundle_off == 0xc8 and health_style > 0, f'{b}: bundle {hex(bundle_off)} and health style {hex(health_style)} resolved')

    img = bytes(image.img)

    def rel(at):
        return at + 5 + struct.unpack_from('<i', img, at + 1)[0]

    site, status, layer_open = found['ui/VitalPanelCall']['rva'], found['ui/HudStatus']['rva'], found['ui/UiLayerOpen']['rva']
    check(status < site < status + 4096, f'{b}: VitalPanelCall {hex(site)} is inside HudStatus {hex(status)}')
    check(img[site] == 0xE8 and rel(site) == layer_open, f'{b}: VitalPanelCall is a 5-byte E8 call to UiLayerOpen ({hex(layer_open)})')
    w = img[site - 29:site]
    check(w[:3] == bytes.fromhex('4c8b88') and struct.unpack_from('<I', w, 3)[0] == bundle_off,
          f'{b}: mov r9, [rax + {hex(bundle_off)}]: the bundle as r9')
    check(w[7:12] == bytes.fromhex('488d4424') + w[11:12] and w[12:17] == bytes.fromhex('4889442428'),
          f'{b}: lea rax, [rsp + n]; mov [rsp + 0x28], rax: the margins')
    check(w[17:22] == bytes.fromhex('c644242001'), f'{b}: mov byte [rsp + 0x20], 1: the enable byte')
    check(w[22:25] == bytes.fromhex('4d8b89') and struct.unpack_from('<I', w, 25)[0] == health_style,
          f'{b}: mov r9, [r9 + {hex(health_style)}]: health\'s frame colour as tint')
    before = img[site - 120:site]
    check(bytes.fromhex('4c89642430') in before, f'{b}: mov [rsp + 0x30], r12 (rectangle pointer) before the call')
    check(bytes.fromhex('4533c0') in before, f'{b}: xor r8d, r8d (unused argument) before the call')
    check(img[layer_open:layer_open + 18] == bytes.fromhex('4c8bdc534881eca000000033c04889542420'),
          f'{b}: UiLayerOpen begins with EMF\'s prologue')

    lo, hi = image.text_va, image.text_va + len(image.text)
    panel_hits = [lo + m.start() for m in rx_panel.finditer(bytes(image.text))]
    bars_hits = [lo + m.start() for m in rx_bars.finditer(bytes(image.text))]
    check(panel_hits == [site - 0x1d], f'{b}: EMF Sig::PanelLayerOpen matches once at {hex(site - 0x1d)} (hits: {[hex(h) for h in panel_hits]})')
    check(len(bars_hits) == 1 and bars_hits[0] < site and site - bars_hits[0] < 0x200,
          f'{b}: EMF Sig::PlayerVitalBar matches once before VitalPanelCall ({[hex(h) for h in bars_hits]})')

    calls = {}
    for at in range(bars_hits[0], site + 1):
        if img[at] == 0xE8:
            calls[at] = rel(at)
    bar_calls = [at for at, t in calls.items() if t == found['ui/ResourceBar']['rva']]
    closes = [at for at, t in calls.items() if t == found['ui/UiScopeClose']['rva']]
    opens = [at for at, t in calls.items() if t == layer_open]
    check(len(bar_calls) == 3 and bar_calls[-1] < min(closes) and len(closes) == 2,
          f'{b}: after the third ResourceBar call the code closes two scopes ({[hex(c) for c in closes]})')
    check(opens == [site], f'{b}: VitalPanelCall is the only UiLayerOpen call between the bars and the panel')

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
        check(sites and any(opens_scope(s + 8) for s in sites),
              f'{b}: "{n}": its FNV-1a 64 hash is a constant in the game\'s code, followed by a UiScopeOpen call')

if missing:
    print(f'NOTE no exe here for client {missing}: skipped')
print(f'ui player bar edits sigdb: {checks} passed')
