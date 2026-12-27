#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Offline checks of kiln.ui.gamehud's HUD parts definitions (sigdb/symbols/client.d/ui-game-hud-parts.json, features
ui.game_hud_parts and ui.game_hud_scale); no game process.

1. The names ui_native_gamehud.cpp reads for the parts are what the two features list (move and hide: the scope and node
   numbers; scale: the drawing context's too), the gate functions the taps use are declared with the right capability and
   modes (schema/registry/gameFunctions.json), and the part table's hashes are the FNV-1a 64 of the scope names.
2. On every client build Kiln has a record of (sigdb/builds/client), with its exe: the copy under
   /mnt/Dongus/kiln-wave/sfi/out/binaries/client-<build>/ or the launcher's exe cache (read as files, never run; never the
   installed game), or only KILN_CLIENT_EXE when it is set: both features resolve, each name of the service resolves to
   what the build's record says, and the scopes of eleven of the thirteen parts are opened with their FNV-1a 64 hash as a
   constant in the game's code, through UiScopeOpen (directly or through a wrapper that calls it); lootLogRoot and
   multiToolRoot are NOT: the game names those two nodes after wrapping an existing node (0xa43910 on 27234833, then the
   node's name setter 0x11fdef0) and no hash of theirs is in the exe, so kiln-core cannot tell them by their hash (printed
   as a note, not checked: docs say so). A build whose exe is not on this machine is skipped and named.
   The play HUD and the menu screens (direct calls, functions from .pdata): every part's scope is opened only by the play
   HUD's function (the one that opens playerStatusParent), except the hotbar and the oxygen meter inside it, which the
   inventory's Backpack and a chest's screen draw too; the play HUD draws those two inside their home,
   doActionbarHudLayer() (its scope open around every call of the hotbar's function), and the menu screens only outside it.
   That is what ui_gamehud_parts_core.h's kHomes rests on: kiln-core edits a part with a home only inside it. The oxygen
   meter is drawn only by the hotbar's function, inside the hotbar's scope: Kiln.Ui's GameHudPartsPlan.ParentOf rests on that.
3. On client 27234833 (enshrouded.exe 598f0973): each new symbol at the RVA below (EMF 0.6.24's signatures name the same
   four), each constant at its value, and the static anchors the layout rests on hold:
   - UiScopeOpen stores the layout node at scope + 8 and clears the outline byte at scope + 0x20; UiScopeClose tests it;
   - UiPopTransform's index arithmetic is the 16-byte entry with its index at +0xc (ui/xform.entry_size, a fixed value);
   - the node position is stored by a two-float setter, mov [rcx + 0x70], rdx;
   - the clip test reads the context's clip area at 0x21d0..0x21dc through the owner's context at +0x18.
   A changed byte in a pattern turns the feature off.
"""
import bisect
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
doc = parts['ui-game-hud-parts.json']
move, scale = doc['features']['ui.game_hud_parts'], doc['features']['ui.game_hud_scale']
code = (root / 'native/core/src/services/ui_native_gamehud.cpp').read_text()

# 1. the code reads what the features list
load = code[code.index('bool load_parts('):code.index('// The game\'s transform stack')]
rows = re.findall(r'\{"(ui/[A-Za-z0-9_.]+)", &l\.[a-z_]+, (true|false)\}', load)
check(len(rows) == 16, 'load_parts reads 16 constants')
move_names = {n for n, only in rows if only == 'false'}
scale_names = {n for n, only in rows}
check(move_names == set(move['constants']), f'the move constants load_parts reads are ui.game_hud_parts\' ({sorted(move_names)})')
check(scale_names == set(scale['constants']), 'all of them are ui.game_hud_scale\'s')
check(set(move['constants']) < set(scale['constants']) and set(move['symbols']) < set(scale['symbols']),
      'scale needs everything move needs, and more')
names_used = set(re.findall(r'"(ui/[A-Za-z0-9_.]+)"', code))
check({'ui/scope.node', 'ui/node.pos'} <= names_used, 'ui_native_gamehud.cpp names the scope and node constants')
tap_syms = {'ui/UiScopeOpen', 'ui/UiScopeClose', 'ui/UiPushTransform', 'ui/UiPopTransform', 'ui/GameUiFrame'}
check({'ui/UiScopeOpen', 'ui/UiScopeClose'} <= set(move['symbols']) and {'ui/UiPushTransform', 'ui/UiPopTransform'} <= set(scale['symbols']),
      'the features list the game functions the taps call')
check('ui/GameUiFrame' in move['symbols'] and 'ui/GameUiFrame' in scale['symbols'], 'both features list the frame tap\'s function')

fns = {e['id']: e for e in json.loads((root / 'schema/registry/gameFunctions.json').read_text())['entries']}
for fid, sym, cap, modes in (('ui.uiScopeClose', 'ui/UiScopeClose', 'ui.game_hud_parts', {'before', 'after'}),
                             ('ui.uiPushTransform', 'ui/UiPushTransform', 'ui.game_hud_scale', {'call'}),
                             ('ui.uiPopTransform', 'ui/UiPopTransform', 'ui.game_hud_scale', {'call'})):
    f = fns[fid]
    check(f['symbol'] == sym and f.get('capability') == cap and set(f['modes']) == modes and f['side'] == 'client',
          f'gate function {fid}: {sym}, capability {cap}, modes {sorted(modes)}')
check({'call', 'after'} <= set(fns['ui.uiScopeOpen']['modes']) and 'capability' not in fns['ui.uiScopeOpen'],
      'ui.uiScopeOpen keeps call (the skills canvas) and adds after, with no capability of its own')
check(all(fns[k]['symbol'] in tap_syms for k in ('ui.uiScopeClose', 'ui.uiPushTransform', 'ui.uiPopTransform')),
      'the gate functions are on symbols the features list')

part_src = (root / 'native/core/src/services/ui_gamehud_parts_core.h').read_text()
scopes = re.findall(r'make\("([a-z_]+)", "([A-Za-z]+)"(?:, (k[A-Za-z]+Home))?\)', part_src)
check([i for i, _, _ in scopes] == ['vitals', 'buffs', 'hotbar', 'compass', 'shroud', 'quests', 'oxygen', 'loot', 'boss',
                                    'crosshair', 'chat', 'notifications', 'multitool', 'stamina_ring'], 'the part table has the 14 ids in order')
home_index = {k: int(v) for k, v in re.findall(r'(k[A-Za-z]+Home) = (\d+)', part_src)}
homes = re.findall(r'\{"([^"]+)", fnv1a64\("\1"\)\}', part_src)
part_home = {scope: homes[home_index[h]] for _, scope, h in scopes if h}
check(homes == ['doActionbarHudLayer()'] and part_home == {'doActionbar': 'doActionbarHudLayer()',
                                                           'headDiveAndGliderParent': 'doActionbarHudLayer()'},
      'the hotbar and the oxygen meter have the home doActionbarHudLayer(); no other part has one')
check(fnv64('playerStatusParent') == 0x9f1a106062b445da and fnv64('doPlayStateUi()') == 0xf5139eefe5b90316 and
      fnv64('floatingResourceWidgetRoot') == 0xf85144829c77c063,
      'the FNV-1a 64 helper matches the part hashes')

play_hide_doc = parts['ui-game-hud-play-hide.json']
play_hide_feat = play_hide_doc['features']['ui.game_hud_play_hide']
play_taps = {t['name']: t for t in fns['ui.playStateUiOpacity'].get('taps', [])}
check('opacity' in play_taps and play_taps['opacity']['symbol'] == 'ui/PlayStateUiOpacity' and
      play_taps['opacity'].get('capability') == 'ui.game_hud_play_hide' and play_taps['opacity'].get('mode') == 'modify',
      'gate function ui.playStateUiOpacity has opacity modify tap on ui/PlayStateUiOpacity for ui.game_hud_play_hide')
check('ui/PlayStateUiOpacity' in play_hide_feat['symbols'] and 'ui/UiApp' in play_hide_feat['symbols'],
      'ui.game_hud_play_hide lists ui/PlayStateUiOpacity and ui/UiApp')

# 2. every client build with an exe here
SERVICE = 'ui-game-hud-parts'
NEWEST = 27234833  # fixed-address checks below are pinned to this build
BINARIES = Path('/mnt/Dongus/kiln-wave/sfi/out/binaries')
RUNNER_BINARIES = Path.home() / 'kiln-runner/game-exes/sfi-binaries'
EXE_CACHE = Path.home() / '.local/state/kiln/exe-cache'
NAMES = ['playerStatusParent', 'buffRow', 'doActionbar', 'compassSurvivalMeterParent', 'meterParent', 'journalInfo',
         'headDiveAndGliderParent', 'lootLogRoot', 'bossRoot', 'crosshairAligner', 'chatParent', 'notificationParent',
         'multiToolRoot', 'floatingResourceWidgetRoot', 'doPlayStateUi()', 'doActionbarHudLayer()']

records = {}
for f in sorted((root / 'sigdb/builds/client').glob('*.json')):
    r = json.loads(f.read_text())
    records[r['sha256']] = r
check(len({r['steam_build'] for r in records.values()}) == len(records) >= 6, f'{len(records)} client build records')
for r in records.values():
    svc = r.get('services', {}).get(SERVICE, {})
    check(set(svc.get('features', {})) == {'ui.game_hud_parts', 'ui.game_hud_scale'} and
          set(svc.get('symbols', {})) == set(doc['symbols']) and
          set(svc.get('constants', {})) == set(doc['constants']),
          f'the {r["steam_build"]} record lists every name of {SERVICE}')


def sha256(path):
    h = hashlib.sha256()
    with open(path, 'rb') as fh:
        for chunk in iter(lambda: fh.read(1 << 22), b''):
            h.update(chunk)
    return h.hexdigest()


exes = {}  # sha -> path
if os.environ.get('KILN_CLIENT_EXE'):
    given = Path(os.environ['KILN_CLIENT_EXE'])
    if given.is_file():
        exes[sha256(given)] = given
else:
    for sha, r in records.items():
        for c in (BINARIES / f'client-{r["steam_build"]}/enshrouded.exe',
                  RUNNER_BINARIES / f'client-{r["steam_build"]}/enshrouded.exe',
                  EXE_CACHE / f'{sha}.exe'):
            if c.is_file():
                check(sha256(c) == sha, f'{c} is client {r["steam_build"]}')
                exes[sha] = c
                break
unknown = [str(p) for sha, p in exes.items() if sha not in records]
check(not unknown, f'every exe given is a build Kiln has a record of ({unknown})')
missing = sorted(r['steam_build'] for sha, r in records.items() if sha not in exes)
if not exes:
    print(f'ui game hud parts sigdb: {checks} passed; no client exe here (set KILN_CLIENT_EXE), resolve checks skipped')
    sys.exit(0)

test_doc = {'symbols': {}, 'constants': {}, 'features': {}}
for d in parts.values():
    for k in ('symbols', 'constants', 'features'):
        test_doc[k].update(copy.deepcopy(d.get(k, {})))


def rel(img, at):
    return at + 5 + struct.unpack_from('<i', img, at + 1)[0]


def functions(image):
    """the function an address is in: .pdata's entries, a chained one folded into the function it continues"""
    img = image.img
    va, size = image.sections['.pdata']
    ents = sorted(e for e in (struct.unpack_from('<III', img, va + i) for i in range(0, size - 11, 12)) if e[0])
    starts = [e[0] for e in ents]

    def of(at):
        i = bisect.bisect_right(starts, at) - 1
        if i < 0 or not ents[i][0] <= at < ents[i][1]:
            return None
        begin, unwind = ents[i][0], ents[i][2]
        for _ in range(16):
            if not (img[unwind] >> 3) & 4:  # UNW_FLAG_CHAININFO
                break
            begin, _end, unwind = struct.unpack_from('<III', img, unwind + 4 + ((img[unwind + 2] + 1) & ~1) * 2)
        return begin
    return of, set(starts)


def direct_callers(image, of, starts):
    """function -> the functions that call or jump to it directly (e8 / e9 rel32)"""
    img, bimg = image.img, bytes(image.img)
    lo, hi = image.text_va, image.text_va + len(image.text)
    out = {}
    for m in re.finditer(b'[\xe8\xe9]', bimg[lo:hi - 5]):
        at = lo + m.start()
        t = rel(img, at)
        if t in starts:
            src = of(at)
            if src is not None:
                out.setdefault(t, set()).add(src)
    return out


def roots(callers, f, stops):
    """where the direct callers of f lead: the names of the stops reached, and every function no one calls directly
    (a hex RVA: called through a pointer)"""
    seen, todo, out = {f}, [f], set()
    while todo:
        g = todo.pop()
        if g in stops:
            out.add(stops[g])
            continue
        if not callers.get(g):
            out.add(hex(g))
            continue
        for c in callers[g] - seen:
            seen.add(c)
            todo.append(c)
    return out


resolved = {}  # build -> (image, found, consts)
for sha, exe in sorted(exes.items(), key=lambda e: records[e[0]]['steam_build']):
    r = records[sha]
    b = r['steam_build']
    image = Image(exe)
    found, consts, feats = Resolver(image, copy.deepcopy(test_doc)).run()
    resolved[b] = (image, found, consts)
    check(feats['ui.game_hud_parts'] and feats['ui.game_hud_scale'] and r['features'].get('ui.game_hud_parts') is True and
          r['features'].get('ui.game_hud_scale') is True, f'{b}: features ui.game_hud_parts and ui.game_hud_scale resolve, as its record says')
    check(feats['ui.game_hud_play_hide'] and found['ui/PlayStateUiOpacity']['ok'],
          f'{b}: feature ui.game_hud_play_hide and ui/PlayStateUiOpacity resolve ({hex(found["ui/PlayStateUiOpacity"]["rva"])})')
    op_rva = found['ui/PlayStateUiOpacity']['rva']
    check(image.img[op_rva:op_rva + 3] == bytes.fromhex('0F28C8') and image.img[op_rva + 3:op_rva + 6] == bytes.fromhex('488D8D'),
          f'{b}: ui/PlayStateUiOpacity lands on movaps xmm1, xmm0; lea rcx, [rbp+disp32]')
    for n in doc['symbols']:
        if n.startswith('@'):  # a probe: a pattern that must match, with no address of its own
            check(found[n]['ok'], f'{b}: {n} matches exactly once')
        else:
            check(found[n]['ok'] and found[n]['rva'] == int(r['symbols'][n], 16), f'{b}: {n} at {r["symbols"][n]}, as its record says')
    for n in doc['constants']:
        check(consts[n]['ok'] and consts[n]['value'] == int(r['constants'][n], 16), f'{b}: {n} = {r["constants"][n]}, as its record says')

    # the parts' scope names and hashes
    img = image.img
    bimg = bytes(img)
    lo, hi = image.text_va, image.text_va + len(image.text)
    OPEN = found['ui/UiScopeOpen']['rva']
    check(all(bimg.find(b'\0' + n.encode() + b'\0') > 0 for n in NAMES), f'{b}: the exe holds all 14 scope names, the UI space\'s and the home\'s as strings')

    def opens_scope(at):
        """a call within 150 bytes after the hash constant that is UiScopeOpen or a function that calls it in its first 64 bytes"""
        for off in range(0, 150):
            if bimg[at + off] != 0xe8:
                continue
            t = rel(img, at + off)
            if t == OPEN:
                return True
            if lo <= t < hi and any(bimg[t + k] == 0xe8 and rel(img, t + k) == OPEN for k in range(0, 64)):
                return True
        return False

    noted = []
    for n in NAMES:
        h = struct.pack('<Q', fnv64(n))
        sites = [lo + m.start() for m in re.finditer(re.escape(h), bimg[lo:hi], re.S)]
        if not sites:
            noted.append(n)
            continue
        check(any(opens_scope(s + 8) for s in sites), f'{b}: "{n}": its FNV-1a 64 hash is a constant in the game\'s code, followed by a UiScopeOpen call')
    check(noted == ['lootLogRoot', 'multiToolRoot'], f'{b}: only lootLogRoot and multiToolRoot have no hash constant in the exe (noted: {noted})')
    print(f'NOTE {b}: {noted} are not opened through UiScopeOpen with their hash on this build: kiln-core cannot see them by hash here')

    # the play HUD and the menu screens
    CLOSE = found['ui/UiScopeClose']['rva']
    of, starts = functions(image)
    callers = direct_callers(image, of, starts)

    def holders(name):
        h = struct.pack('<Q', fnv64(name))
        return [(lo + m.start(), of(lo + m.start())) for m in re.finditer(re.escape(h), bimg[lo:hi])]

    def lea_rcx_rbp(a):
        if bimg[a:a + 3] == b'\x48\x8d\x4d':
            return struct.unpack_from('<b', img, a + 3)[0], 4
        if bimg[a:a + 3] == b'\x48\x8d\x8d':
            return struct.unpack_from('<i', img, a + 3)[0], 7
        return None, 0

    def opens(t):  # UiScopeOpen, or a wrapper that calls it in its first 64 bytes (as opens_scope above)
        return t == OPEN or lo <= t < hi and any(bimg[t + k] == 0xe8 and rel(img, t + k) == OPEN for k in range(64))

    def span(site, f):
        """the scope f opens right after a name's hash constant (lea rcx, [rbp + d] before the open): (the open, d, f's closes
        of the same scope after it), None where it cannot be told"""
        o = next((a for a in range(site, site + 0x80) if bimg[a] == 0xe8 and opens(rel(img, a))), None)
        disp = next((d for a in range(o - 4, o - 0x60, -1) for d, k in [lea_rcx_rbp(a)] if d is not None and a + k <= o), None) if o else None
        closes = [a + k for a in range(o, o + 0x2000) for d, k in [lea_rcx_rbp(a)] if d is not None and d == disp and
                  bimg[a + k] == 0xe8 and rel(img, a + k) == CLOSE and of(a) == f] if disp is not None else []
        return o, disp, closes

    def calls(f, t):
        return [a for a in range(f, f + 0x4000) if bimg[a] == 0xe8 and rel(img, a) == t and of(a) == f]

    hud = {f for _, f in holders('playerStatusParent')}
    check(len(hud) == 1 and None not in hud, f'{b}: one function opens playerStatusParent (the play HUD\'s)')
    hud = hud.pop()
    for n in NAMES[:13]:
        fns = {f for _, f in holders(n)}
        if not fns or n in part_home:
            continue
        reach = set().union(*(roots(callers, f, {hud: 'hud'}) for f in fns))
        check(reach == {'hud'}, f'{b}: "{n}" is opened only by the play HUD (its callers lead nowhere else: {sorted(reach)})')
    # The ring sits beside the ordinary play HUD in PlayStateUi, inside the opacity scope.
    play = found['ui/PlayStateUi']['rva']
    ring = {f for _, f in holders('floatingResourceWidgetRoot')}
    check(len(ring) == 1 and roots(callers, next(iter(ring)), {play: 'play'}) == {'play'},
          f'{b}: only PlayStateUi reaches the stamina ring')
    world = callers[next(iter(ring))]
    close = found['ui/PlayHudClose']['rva']
    check(len(world) == 1 and all(calls(play, target) and all(op_rva < c < close for c in calls(play, target))
                                  for target in (hud, next(iter(world)))),
          f'{b}: the game draws its status bars and world HUD inside the opacity scope')
    # the hotbar and the oxygen meter: one function each, the meter's called only by the hotbar's, inside its scope. The play
    # HUD draws them only inside the home, the menu screens only outside it.
    sites = {n: holders(n) for n in ('doActionbar', 'headDiveAndGliderParent', homes[0])}
    check(all(len(v) == 1 and v[0][1] for v in sites.values()), f'{b}: one function each opens the hotbar, the oxygen meter and {homes[0]}')
    (bar_site, bar), (_, oxy), (home_site, home) = (sites[n][0] for n in ('doActionbar', 'headDiveAndGliderParent', homes[0]))
    check(roots(callers, home, {hud: 'hud'}) == {'hud'}, f'{b}: {homes[0]} is opened only by the play HUD')
    menus = {c: roots(callers, c, {hud: 'hud', home: 'home'}) for c in callers.get(bar, set()) - {home}}
    check(home in callers.get(bar, set()) and menus and not any({'hud', 'home'} & r for r in menus.values()),
          f'{b}: the hotbar is drawn by the play HUD only inside {homes[0]}, and by menu screens only outside the play HUD '
          f'({ {hex(c): sorted(r) for c, r in menus.items()} })')
    o, disp, closes = span(home_site, home)
    drawn = calls(home, bar)
    check(disp is not None and len(closes) == 1 and drawn and all(o < c < closes[0] for c in drawn),
          f'{b}: {homes[0]}\'s scope (rbp{disp or 0:+#x}) is open around every call of the hotbar\'s function')
    check(callers.get(oxy) == {bar}, f'{b}: only the hotbar\'s function draws the oxygen meter')
    o, disp, closes = span(bar_site, bar)
    drawn = calls(bar, oxy)
    check(disp is not None and len(closes) == 1 and drawn and all(o < c < closes[0] for c in drawn),
          f'{b}: the hotbar\'s scope (rbp{disp or 0:+#x}) is open around the oxygen meter (Kiln.Ui\'s GameHudPartsPlan.ParentOf)')

if missing:
    print(f'NOTE no exe here for client {missing}: skipped')

# 3. the static anchors on 27234833
if NEWEST not in resolved:
    print(f'ui game hud parts sigdb: {checks} passed; no client {NEWEST} exe here, its anchor checks skipped')
    sys.exit(0)
image, found, consts = resolved[NEWEST]
img = image.img
lo, hi = image.text_va, image.text_va + len(image.text)
rva = {n: found[n]['rva'] for n in ('ui/UiScopeOpen', 'ui/UiScopeClose', 'ui/UiPushTransform', 'ui/UiPopTransform')}
check(rva == {'ui/UiScopeOpen': 0xa43890, 'ui/UiScopeClose': 0xa46e00, 'ui/UiPushTransform': 0x11f39d0,
              'ui/UiPopTransform': 0x11f1780}, 'UiScopeOpen 0xa43890, UiScopeClose 0xa46e00, UiPushTransform 0x11f39d0, UiPopTransform 0x11f1780')
vals = {n: consts[n]['value'] for n in move['constants'] + scale['constants']}
check(vals == {'ui/scope.node': 0x8, 'ui/scope.outline': 0x20, 'ui/node.pos': 0x70, 'ui/node.rect': 0x114, 'ui/node.owner': 0x50,
               'ui/owner.ctx': 0x18, 'ui/ctx.kind': 0x8, 'ui/ctx.kind_draw': 0x4, 'ui/ctx.draw_list': 0x6ce0,
               'ui/ctx.clip': 0x21d0, 'ui/ctx.xforms': 0x21e0, 'ui/ctx.xform_index': 0x4208, 'ui/ctx.xform_count': 0x4210,
               'ui/xform.entry_size': 0x10, 'ui/dl.xform_index': 0x3522c, 'ui/dl.xform_flag': 0x352d2},
      'scope node 8, outline 0x20, node position 0x70, rect 0x114, owner 0x50, context 0x18, kind 8 = 4, draw list 0x6ce0, clip 0x21d0, '
      'transform entries 0x21e0, index 0x4208, count 0x4210, entry 16, draw list index 0x3522c, flag 0x352d2')
check(consts['ui/scope.outline'].get('source', '').startswith('2 captures'), 'the outline offset has its two votes (open and close)')


def hit(pattern):
    regex, _holes, _n = parse(pattern)
    hits = [m.start() for m in regex.finditer(bytes(img[lo:hi]))]
    return [lo + h for h in hits]


# UiScopeOpen: the node is stored at scope + 8 (mov [rdi+8], rax), the outline byte cleared (mov byte [rdi+0x20], 0)
o = rva['ui/UiScopeOpen']
check(img[o + 0x3d:o + 0x41] == bytes.fromhex('48894708') and img[o + 0x59:o + 0x5d] == bytes.fromhex('C6472000'),
      'UiScopeOpen stores the layout node at scope + 8 and clears the byte at scope + 0x20')
check(img[o + 0x25:o + 0x2d] == bytes.fromhex('48C7470800000000'), 'it zeroes scope[1] first (the node is made after)')
# UiScopeClose: cmp byte [rcx+0x20], 0 and the node at [rcx+8]
c = rva['ui/UiScopeClose']
check(img[c + 0xf:c + 0x13] == bytes.fromhex('80792000') and img[c + 0x18:c + 0x1c] == bytes.fromhex('488B4908'),
      'UiScopeClose tests the outline byte at scope + 0x20 and draws the node at scope + 8')
# UiPopTransform: entry = index * 16, its index at +0xc; the count, the stack of indices, the entries
p = rva['ui/UiPopTransform']
check(img[p + 0x39:p + 0x41] == bytes.fromhex('4803C90FB744C80C'),
      'UiPopTransform reads an entry\'s index as word [entries + (index + index) * 8 + 0xc]: 16-byte entries, index at +0xc')
u32 = lambda at: struct.unpack_from('<I', img, at)[0]
check(u32(p + 0x7) == 0x4210 and u32(p + 0x29) == 0x4208 and u32(p + 0x35) == 0x21e0 and u32(p + 0x44) == 0x6ce0,
      "the stack's count is at +0x4210, its u16 index stack at +0x4208, its entries at +0x21e0, the draw list at +0x6ce0")
check(u32(p + 0x4b) == 0x3522c and img[p + 0x58:p + 0x5c] == bytes.fromhex('C681D252') and u32(p + 0x5a) == 0x352d2 and
      img[p + 0x5e] == 0, "a pop sets the draw list's transform word at +0x3522c, and only then the byte at +0x352d2 to 0")
# UiPushTransform: the three floats are read from the argument as a double and a dword (scale, tx / ty, as {scale, tx, ty})
q = rva['ui/UiPushTransform']
check(img[q + 0x14:q + 0x18] == bytes.fromhex('83790804') and img[q + 0x1b:q + 0x1f] == bytes.fromhex('F20F1002'),
      'UiPushTransform checks the context\'s kind and reads the transform as 8 + 4 bytes from its argument')
# the node's position setter
setter = hit('48 89 51 70 C3 CC CC CC CC CC CC CC CC CC CC CC 0F 10 02 0F 11 81 A8 00 00 00 C3')
check(setter == [0x11fe340], 'the node position setter (mov [rcx + 0x70], rdx; ret) is one function, 0x11fe340')
# the clip test
clip = hit('0F 2F 5A 04 72 ?? F3 0F 10 42 0C F3 0F 58 42 04 0F 2F C3 76 ?? 48 8B 40 18 0F 2F 90 D0 21 00 00')
check(len(clip) == 1 and img[clip[0] + 25:clip[0] + 32] == bytes.fromhex('0F2F90D0210000') and
      img[clip[0] + 34:clip[0] + 42] == bytes.fromhex('F30F1080D8210000'),
      "the clip test reads the context's clip x at +0x21d0 and its width at +0x21d8 through the owner's context at +0x18")
check(img[clip[0] + 55:clip[0] + 62] == bytes.fromhex('0F2F98D4210000'), 'and its y at +0x21d4')

print(f'ui game hud parts sigdb: {checks} passed')
