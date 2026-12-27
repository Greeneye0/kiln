#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Offline checks of kiln.ui.gamehud's key-hint bar definitions (sigdb/symbols/client.d/ui-game-hud.json, feature
ui.game_hints, and the optional draw-site symbols ui/ActionHintDraw, ui/ActionHintDrawCall, ui/ActionHintBindingDraw,
ui/hint.chosen, ui/hint.hide_glyph); no game process.

1. Code, registry and site-contract wiring: ui_native_gamehud.cpp names the symbols and constants ui-game-hud.json
   declares; schema/registry/gameFunctions.json declares ui.actionHintDraw with its bindingDraw tap on
   ui/ActionHintDrawCall (reading rcx and rdx, mutatesMemory); sites-ui-core-client.json pins rcx and rdx there;
   the optional draw-site names stay outside features['ui.game_hints'] so a build without them degrades gracefully.
2. On every client exe at hand (KILN_CLIENT_EXE, else /mnt/Dongus/kiln-wave/sfi/out/binaries, ~/kiln-runner/game-exes,
   or ~/.local/state/kiln/exe-cache): all new symbols resolve uniquely, ui/hint.chosen == 0xb0, ui/hint.hide_glyph == 0x29,
   ui/ActionHintDrawCall lands on an E8 call to ui/ActionHintBindingDraw, ui/ActionHint calls ui/ActionHintDraw twice,
   ui/ActionHintBindingDraw tests [rdi + 0x29] before both combo-draw calls, and the site pin checks pass. Set
   KILN_FPTOOL to the host kiln-fptool path to also run the core's register contract checks.
3. On client 27410447 (189a2b13): exact RVAs match the build record and the expected addresses, and breaking the
   ActionHintDrawCall pattern leaves ui/ActionHintDrawCall unresolved while ui.game_hints stays true.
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
ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / 'tools/sigport'))
from peimg import Image  # noqa: E402
from sides import compose  # noqa: E402
from sigdb_check import Resolver, check_sites  # noqa: E402

checks = 0


def check(ok, text):
    global checks
    checks += 1
    if not ok:
        raise AssertionError(text)
    print('PASS ' + text, flush=True)


def sha256(path):
    h = hashlib.sha256()
    with open(path, 'rb') as fh:
        for chunk in iter(lambda: fh.read(1 << 22), b''):
            h.update(chunk)
    return h.hexdigest()


def rel(img, at):
    return at + 5 + struct.unpack_from('<i', img, at + 1)[0]


parts = {name: doc for name, doc, _ in compose('client')}
doc = parts['ui-game-hud.json']
hints_feat = doc['features']['ui.game_hints']
sites_doc = parts['sites-ui-core-client.json']['sites']
code = (ROOT / 'native/core/src/services/ui_native_gamehud.cpp').read_text()

# 1. Code, registry and site-contract wiring
for sym in ('ui/ActionHints', 'ui/ActionHint', 'ui/ActionHintCopied', 'ui/ActionHintDrawCall'):
    check(f'"{sym}"' in code, f'ui_native_gamehud.cpp references {sym}')
for cst in ('ui/hint.copy', 'ui/hint.chosen', 'ui/hint.hide_glyph'):
    check(f'"{cst}"' in code, f'ui_native_gamehud.cpp references {cst}')
for sym in ('ui/ActionHintDraw', 'ui/ActionHintDrawCall', '@ui/ActionHintBindingDraw.hide',
            '@ui/ActionHintBindingDraw.text', '@ui/ActionHint.chosen'):
    check(sym in doc['symbols'], f'ui-game-hud.json defines {sym}')
    check(sym not in hints_feat['symbols'], f'{sym} stays outside ui.game_hints feature for graceful fallback')
for cst in ('ui/hint.chosen', 'ui/hint.hide_glyph', 'ui/hint.draw_params_below', 'ui/hint.draw_record_below',
            'ui/hint.draw_text', 'ui/hint.secondary'):
    check(cst in doc['constants'], f'ui-game-hud.json declares {cst}')
    check(cst not in hints_feat['constants'], f'{cst} stays outside ui.game_hints feature for graceful fallback')

fns = {e['id']: e for e in json.loads((ROOT / 'schema/registry/gameFunctions.json').read_text())['entries']}
fn_draw = fns['ui.actionHintDraw']
check(fn_draw['symbol'] == 'ui/ActionHintDraw' and fn_draw.get('capability') == 'ui.game_hints' and
      fn_draw['side'] == 'client' and fn_draw['modes'] == [],
      'gameFunctions ui.actionHintDraw targets ui/ActionHintDraw on client with taps only')
taps = {t['name']: t for t in fn_draw.get('taps', [])}
check('bindingDraw' in taps and taps['bindingDraw']['symbol'] == 'ui/ActionHintDrawCall' and
      taps['bindingDraw']['mode'] == 'observe' and taps['bindingDraw'].get('mutatesMemory') is True and
      [(r['name'], r['reg']) for r in taps['bindingDraw']['reads']] == [('record', 'rcx'), ('params', 'rdx')],
      'ui.actionHintDraw.bindingDraw tap observes ui/ActionHintDrawCall reading rcx and rdx with mutatesMemory')
check('ui/ActionHintDrawCall' in sites_doc and set(sites_doc['ui/ActionHintDrawCall'].get('reads', {})) == {'rcx', 'rdx'},
      'sites-ui-core-client.json contracts rcx and rdx at ui/ActionHintDrawCall')

# 2. Resolve against available client exes
EXPECTED_27410447 = {
    'ui/ActionHints': 0xd004e0,
    'ui/ActionHint': 0xcffd30,
    'ui/ActionHintCopied': 0xcffe6b,
    'ui/ActionHintDraw': 0xd006f0,
    'ui/ActionHintDrawCall': 0xd00850,
    'ui/ActionHintBindingDraw': 0xb46d60,
}
BINARIES = Path('/mnt/Dongus/kiln-wave/sfi/out/binaries')
RUNNER_BINARIES = Path.home() / 'kiln-runner/game-exes/sfi-binaries'
EXE_CACHE = Path(os.environ.get('KILN_GAME_EXES_CACHE', Path.home() / '.local/state/kiln/exe-cache'))

records = {}
for f in sorted((ROOT / 'sigdb/builds/client').glob('*.json')):
    r = json.loads(f.read_text())
    records[r['sha256']] = r

exes = {}
if os.environ.get('KILN_CLIENT_EXE'):
    given = Path(os.environ['KILN_CLIENT_EXE'])
    if given.is_file():
        exes[sha256(given)] = given
else:
    for sha, r in records.items():
        for c in (BINARIES / f'client-{r["steam_build"]}/enshrouded.exe',
                  RUNNER_BINARIES / f'client-{r["steam_build"]}/enshrouded.exe',
                  EXE_CACHE / f'{sha}.exe'):
            if c.is_file() and sha256(c) == sha:
                exes[sha] = c
                break

if not exes:
    print(f'ui game hints sigdb: {checks} passed; no client exe here (set KILN_CLIENT_EXE), resolve checks skipped')
    sys.exit(0)

# Resolve the self-contained hint definitions only. Do not retain seven entire PE images at once.
test_doc = {'symbols': {k: v for k, v in doc['symbols'].items() if k.lstrip('@').startswith('ui/ActionHint')},
            'constants': doc['constants'], 'features': {'ui.game_hints': hints_feat}, 'sites': sites_doc}
fptool = os.environ.get('KILN_FPTOOL')

current = None
for sha, exe in sorted(exes.items(), key=lambda e: records[e[0]]['steam_build']):
    r = records[sha]
    b = r['steam_build']
    image = Image(exe)
    res = Resolver(image, copy.deepcopy(test_doc))
    found, consts, feats = res.run()
    if b == 27410447:
        current = (image, found, r)

    for sym in ('ui/ActionHints', 'ui/ActionHint', 'ui/ActionHintCopied', 'ui/ActionHintDraw',
                'ui/ActionHintDrawCall', 'ui/ActionHintBindingDraw', '@ui/ActionHintBindingDraw.hide',
                '@ui/ActionHint.chosen'):
        check(found.get(sym, {}).get('ok'), f'{b}: {sym} resolves uniquely')

    check(consts['ui/hint.chosen']['ok'] and consts['ui/hint.chosen']['value'] == 0xb0,
          f'{b}: ui/hint.chosen == 0xb0')
    check(consts['ui/hint.hide_glyph']['ok'] and consts['ui/hint.hide_glyph']['value'] == 0x29,
          f'{b}: ui/hint.hide_glyph == 0x29')
    check(consts['ui/hint.record_last']['ok'] and consts['ui/hint.record_last']['value'] == 0xc0,
          f'{b}: ui/hint.record_last == 0xc0')

    img = bytes(image.img)
    draw_fn = found['ui/ActionHintDraw']['rva']
    draw_call = found['ui/ActionHintDrawCall']['rva']
    bind_fn = found['ui/ActionHintBindingDraw']['rva']
    check(img[draw_call] == 0xe8 and rel(img, draw_call) == bind_fn,
          f'{b}: ui/ActionHintDrawCall ({draw_call:#x}) is E8 call to ui/ActionHintBindingDraw ({bind_fn:#x})')
    check(img[draw_call-0xd2:draw_call-0xcd] == bytes.fromhex('48 8d 54 24 40') and
          img[draw_call-0x56:draw_call-0x4e] == bytes.fromhex('48 8d 8c 24 c0 00 00 00'),
          f'{b}: lea rdx,[rsp+0x40] and lea rcx,[rsp+0xc0] before the call')
    # ActionHint calls ActionHintDraw twice (with and without toggle switch)
    ah = found['ui/ActionHint']['rva']
    ah_calls = [ah + off for off in range(0, 0x760) if img[ah + off] == 0xe8 and rel(img, ah + off) == draw_fn]
    check(len(ah_calls) == 2, f'{b}: ui/ActionHint calls ui/ActionHintDraw twice ({[hex(x) for x in ah_calls]})')
    check(consts['ui/hint.draw_text']['ok'] and consts['ui/hint.draw_text']['value'] == 0x58,
          f'{b}: doActionBindingInputHint reads the copied label at params+0x58')
    if feats['ui.game_hints']:
        # ActionHint's rbp is rsp+0x100 at both calls. The call, push rdi and sub rsp put the
        # draw's rsp another 0x1a0 below it. Check the actual prologues before using these distances.
        check(img[ah:ah+20] == bytes.fromhex('40 55 53 56 57 48 8d ac 24 08 fe ff ff 48 81 ec f8 02 00 00') and
              img[draw_fn:draw_fn+13] == bytes.fromhex('48 89 5c 24 08 57 48 81 ec 90 01 00 00') and
              consts['ui/hint.draw_params_below']['value'] == 0x2a0 - 0x40 and
              consts['ui/hint.draw_record_below']['value'] == 0x2a0 - 0xc0,
              f'{b}: the two stack slots match ActionHint rbp and ActionHintDraw rsp')
        # movups xmm3,[rdi+0x40], psrldq xmm3,1, test low byte, choose mode 3 or 6.
        select = rel(img, ah + 0x1ed)
        table = struct.unpack_from('<I', img, select + 0x62)[0]
        modes = struct.unpack_from('<6I', img, table)
        check(consts['ui/hint.secondary']['value'] == 0x41 and
              img[ah+0x68:ah+0x6c] == bytes.fromhex('0f 10 5f 40') and
              img[ah+0x1a6:ah+0x1b1] == bytes.fromhex('66 0f 73 db 01 66 0f 7e d8 84 c0') and
              img[ah+0x1bd:ah+0x1cc] == bytes.fromhex('b9 03 00 00 00 41 b9 06 00 00 00 44 0f 45 c9') and
              img[modes[2]:modes[2]+7] == bytes.fromhex('0f 10 87 92 00 00 00') and
              img[modes[5]:modes[5]+4] == bytes.fromhex('0f 10 47 30'),
              f'{b}: entry+0x41 forces the pad or keyboard secondary at +0x92 or +0x30')
        # A nonzero marker survives the presence check. The bar zeroes both pointers that would
        # lead to a direct combo draw. The hold helper returns zero unless kind is 1 or 6.
        bar = found['ui/ActionHints']['rva']
        present = rel(img, ah + 0x219)
        hold_op = rel(img, rel(img, ah + 0x274) + 0x8f)
        check(img[present:present+7] == bytes.fromhex('80 39 00 0f 95 c0 c3') and
              img[bar+0x174:bar+0x184] == bytes.fromhex('48 8d 55 df 0f 57 c0 f3 0f 11 75 ff 0f 11 45 ef') and
              img[ah+0x4f0:ah+0x4fe] == bytes.fromhex('48 8b 46 18 48 0b 46 10 0f 84 f1 00 00 00') and
              img[hold_op+0xab:hold_op+0xbc] == bytes.fromhex('41 8b d2 83 ea 01 74 2c 83 fa 05 0f 85 68 ff ff ff') and
              img[hold_op+0x24:hold_op+0x27] == bytes.fromhex('0f 57 c0'),
              f'{b}: bar skips direct combo draw and hold progress ignores the no-cap kind')
    # doActionBindingInputHint checks [rdi + 0x29] before both combo-draw calls (before and after label)
    hide_checks = [bind_fn + m.start() for m in re.finditer(re.escape(b'\x80\x7f\x29\x00\x75'), img[bind_fn:bind_fn + 0xa00])]
    check(len(hide_checks) == 2, f'{b}: ui/ActionHintBindingDraw checks [rdi+0x29] twice ({[hex(x) for x in hide_checks]})')

    # Site pin checks on the four hint-bar mid links
    site_subset = {'sites': {k: test_doc['sites'][k] for k in ('ui/ActionHints', 'ui/ActionHint',
                                                                'ui/ActionHintCopied', 'ui/ActionHintDrawCall')}}
    _sres, bad = check_sites(site_subset, res, found, consts, str(exe), fptool)
    check(bad == 0, f'{b}: site pin checks pass for all four hint-bar mid links')

    check(feats['ui.game_hints'] == (b >= 27054636), f'{b}: ui.game_hints availability matches text flag support')

# 3. Pinned 27410447 checks + graceful fallback check
if current:
    image, found, rec = current
    for sym, want in EXPECTED_27410447.items():
        check(found[sym]['rva'] == want and int(rec['symbols'][sym], 16) == want,
              f'27410447: {sym} == {want:#x} (matches build record)')
    check(int(rec['constants']['ui/hint.chosen'], 16) == 0xb0 and
          int(rec['constants']['ui/hint.hide_glyph'], 16) == 0x29,
          '27410447: build record carries ui/hint.chosen=0xb0 and ui/hint.hide_glyph=0x29')

    # Mutate ActionHintDrawCall pattern: it must stop resolving while ui.game_hints stays true
    broken = copy.deepcopy(test_doc)
    broken['symbols']['ui/ActionHintDrawCall']['find'][0]['pattern'] = 'CC CC CC CC CC CC CC CC'
    bfound, _bconsts, bfeats = Resolver(image, broken).run()
    check(not bfound['ui/ActionHintDrawCall']['ok'] and bfeats['ui.game_hints'],
          '27410447: missing ui/ActionHintDrawCall keeps ui.game_hints feature open for graceful fallback')

    # A different last dword in the second copy must not invalidate ActionHint's required record_last.
    changed = copy.copy(image)
    changed.img = bytearray(image.img)
    changed.img[found['ui/ActionHintDrawCall']['rva'] - 96] ^= 4
    _found, changed_consts, changed_feats = Resolver(changed, test_doc).run()
    check(not _found['ui/ActionHintDrawCall']['ok'] and changed_feats['ui.game_hints'] and
          changed_consts['ui/hint.record_last']['value'] == 0xc0,
          '27410447: a changed second copy cannot close the original hint feature')

print(f'ui game hints sigdb: {checks} passed ({len(exes)} client build(s) checked)')
