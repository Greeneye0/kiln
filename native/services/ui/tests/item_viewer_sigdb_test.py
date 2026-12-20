#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Offline checks of the item tooltip's sigdb definitions (sigdb/symbols/client.d/ui-popups.json, feature
ui.item_viewer_popup, GitHub issue 360); no game process.

1. The feature's names: every sigdb name popups.cpp reaches for the tooltip is gated by ui.item_viewer_popup, which
   requires ui.popups; the gameFunctions entry ui.itemViewerWindow names the same symbol and tap.
2. On every supported client build whose exe copy is here (the wave's static copies and the exe cache, read as files,
   never run; KILN_CLIENT_EXE_DIR overrides the copies' folder): the feature resolves to the function and tap this
   test names, and the static anchors popups.cpp relies on hold there:
   - ItemViewerWindow returns at once when its view holds no item, before it opens anything (the tap is not reached
     without a tooltip: no cost while none is open);
   - it opens the window "itemViewerWindow" and the panel frame "itemViewerContainer", whose node (the frame's second
     word) is the node it reads through UiNodeRect and the node in rcx at the tap;
   - the tap's call is UiNodeSetOffset, mov [rcx+0x70], rdx; ret (rdx the panel's {x, y});
   - no branch of the function lands inside the tap's patch range (the checked mid-hook relocates whole instructions);
   - the chest window (ui/ChestWindow) calls it.
3. A changed byte in either pattern turns the feature off.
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
root = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(root / 'tools/sigport'))
from game_functions import symbols_bound_in  # noqa: E402
from peimg import Image  # noqa: E402
from sides import compose  # noqa: E402
from sigdb_check import Resolver  # noqa: E402

checks = 0


def check(ok, text):
    global checks
    checks += 1
    if not ok:
        raise AssertionError(text)
    print('PASS ' + text, flush=True)


parts = {name: doc for name, doc, _ in compose('client')}
doc = parts['ui-popups.json']
feature = doc['features']['ui.item_viewer_popup']
popups_feature = doc['features']['ui.popups']
error_feature = parts['ui.json']['features']['ui.error_popup']
code = (root / 'native/services/ui/popups.cpp').read_text()

# ---- 1. the names ----
check(feature.get('requires') == ['ui.popups'], 'ui.item_viewer_popup requires ui.popups')
check({'ui/ItemViewerWindow', 'ui/ItemViewerPlace', 'ui/UiNodeRect', 'ui/GameUiFrame'} <= set(feature['symbols']) and
      'ui/node.rect' in feature['constants'], 'ui.item_viewer_popup gates the function, its tap and the node rect')
gated = set()
for f in (feature, popups_feature, error_feature):
    gated |= set(f['symbols']) | set(f['constants'])
used = set(re.findall(r'"(ui/[A-Za-z0-9_.]+)"', code)) | symbols_bound_in(code, root)
check('ui/ItemViewerPlace' in used, 'popups.cpp reaches the tooltip\'s place tap')
check('ui/ItemViewerWindow' not in used,
      'popups.cpp hooks no more of the tooltip than the tap (the function is in the feature only as its scope)')
check(used <= gated, f'popups.cpp reads only names its features gate ({sorted(used - gated)} not gated)')
check('feat("ui.item_viewer_popup")' in code, 'popups.cpp asks for ui.item_viewer_popup')
entries = {e['id']: e for e in json.loads((root / 'schema/registry/gameFunctions.json').read_text())['entries']}
entry = entries['ui.itemViewerWindow']
check(entry['symbol'] == 'ui/ItemViewerWindow' and entry['capability'] == 'ui.item_viewer_popup' and
      [(t['name'], t['symbol'], t['mode'], t['checked']) for t in entry['taps']] == [('place', 'ui/ItemViewerPlace', 'observe', True)],
      'gameFunctions ui.itemViewerWindow: symbol, capability and one checked observe tap "place"')
check([(r['name'], r['reg']) for r in entry['taps'][0]['reads']] == [('node', 'rcx'), ('position', 'rdx')] and
      not entry['taps'][0].get('writes'), 'the tap reads rcx (node) and rdx (position) and writes nothing')

# ---- 2. every supported client build ----
# steam build: (exe sha256, ItemViewerWindow, ItemViewerPlace, ChestWindow) from static analysis (capstone) of each exe
BUILDS = {
    26404966: ('ce6fdba63e27744943b695921383a29133285d359e07671f6ca33a47e2147618', 0xc13fc0, 0xc1421c),
    26430625: ('5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77', 0xc140a0, 0xc142fc),
    27054636: ('9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c', 0xc1fc50, 0xc1feac),
    27063612: ('20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d', 0xc1fbe0, 0xc1fe3c),
    27093864: ('12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33', 0xc20170, 0xc203cc),
    27234833: ('598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6', 0xc203f0, 0xc2064c),
    27410447: ('189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478', 0xc204c0, 0xc2071c),
}
records = {}
for p in sorted((root / 'sigdb/builds/client').glob('*.json')):
    r = json.loads(p.read_text())
    records[r['steam_build']] = r
check(set(BUILDS) == set(records), f'this test names every client build sigdb has a record of ({sorted(records)})')

copies = Path(os.environ.get('KILN_CLIENT_EXE_DIR') or '/mnt/Dongus/kiln-wave/sfi/out/binaries')
cache = Path.home() / '.local/state/kiln/exe-cache'

symbols = copy.deepcopy(doc['symbols'])
for name in ('ui/GameUiFrame', 'ui/ChestWindow'):
    symbols[name] = parts['ui.json']['symbols'][name]
symbols['ui/UiScopeOpen'] = parts['map-view.json']['symbols']['ui/UiScopeOpen']
symbols['skills/UiLayerBegin'] = parts['skills-canvas.json']['symbols']['skills/UiLayerBegin']
test_doc = {'symbols': symbols, 'constants': doc['constants'],
            'features': {'ui.popups': popups_feature, 'ui.item_viewer_popup': feature}}


def rel(img, at):
    return at + 5 + struct.unpack_from('<i', img, at + 1)[0]


def lea_target(img, at):
    return at + 7 + struct.unpack_from('<i', img, at + 3)[0]


def cstr(img, at):
    return img[at:img.index(b'\0', at)]


def branches(img, lo, hi):
    """(site, target) of every rel8/rel32 jcc/jmp/call between lo and hi, decoded linearly (enough for this function:
    capstone shows it decodes without a gap)."""
    try:
        import capstone
    except ImportError:
        return None
    md = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)
    out = []
    end = lo
    for i in md.disasm(img[lo:hi], lo):
        end = i.address + i.size
        if i.mnemonic.startswith('j') or i.mnemonic == 'call':
            try:
                out.append((i.address, int(i.op_str, 16)))
            except ValueError:
                pass
    return out if end >= hi - 16 else None


seen = []
first = None
for build, (sha, fn_rva, tap_rva) in sorted(BUILDS.items()):
    exe = copies / f'client-{build}/enshrouded.exe'
    if not exe.is_file():
        exe = cache / f'{sha}.exe'
    if not exe.is_file():
        print(f'SKIP client {build}: no exe copy (set KILN_CLIENT_EXE_DIR to the static copies)')
        continue
    raw = exe.read_bytes()
    check(hashlib.sha256(raw).hexdigest() == sha == records[build]['sha256'], f'{build}: the exe copy is {sha[:8]}')
    image = Image(exe)
    img = image.img
    found, consts, feats = Resolver(image, copy.deepcopy(test_doc)).run()
    check(feats['ui.popups'] and feats['ui.item_viewer_popup'], f'{build}: ui.popups and ui.item_viewer_popup resolve')
    fn, tap = found['ui/ItemViewerWindow']['rva'], found['ui/ItemViewerPlace']['rva']
    check((fn, tap) == (fn_rva, tap_rva) and tap == fn + 0x25c,
          f'{build}: ItemViewerWindow {fn:#x}, its place tap {tap:#x} (function + 0x25c)')
    rec = records[build]['symbols']
    if 'ui/ItemViewerWindow' in rec:
        check(int(rec['ui/ItemViewerWindow'], 16) == fn and int(rec['ui/ItemViewerPlace'], 16) == tap and
              records[build]['features'].get('ui.item_viewer_popup') is True, f'{build}: the build record says the same')
    node_rect = found['ui/UiNodeRect']['rva']
    check(img[node_rect:node_rect + 8] == bytes.fromhex('488D81') + struct.pack('<I', consts['ui/node.rect']['value']) + b'\xc3',
          f'{build}: UiNodeRect is lea rax,[rcx+{consts["ui/node.rect"]["value"]:#x}]; ret')
    # no item, no tooltip: cmp dword [rcx+8], 0; je <epilogue> before anything is opened
    check(img[fn + 0xf:fn + 0x13] == bytes.fromhex('83790800') and img[fn + 0x19:fn + 0x1b] == b'\x0f\x84',
          f'{build}: the function returns before opening anything when its view holds no item')
    skip_to = fn + 0x1f + struct.unpack_from('<i', img, fn + 0x1b)[0]
    check(tap < skip_to and img[skip_to:skip_to + 8] == bytes.fromhex('488B9C2418010000'),
          f'{build}: that branch jumps past the tap to the epilogue ({skip_to:#x})')
    # the window and the panel frame
    check(cstr(img, lea_target(img, fn + 0x23)) == b'itemViewerWindow' and rel(img, fn + 0x71) == found['skills/UiLayerBegin']['rva'],
          f'{build}: it opens the window "itemViewerWindow" (UiLayerBegin)')
    check(cstr(img, lea_target(img, fn + 0xb3)) == b'itemViewerContainer' and
          img[fn + 0xd7:fn + 0xdc] == bytes.fromhex('488D4C2448') and rel(img, fn + 0xe1) == found['ui/UiScopeOpen']['rva'],
          f'{build}: the panel frame "itemViewerContainer" is opened at rsp+0x48 (its node at rsp+0x50)')
    # the node it measures and the node it places: [rsp+0x50] both times
    check(img[fn + 0x14b:fn + 0x150] == bytes.fromhex('488B4C2450') and rel(img, fn + 0x154) == node_rect,
          f'{build}: it reads the panel node\'s rect through UiNodeRect([rsp+0x50])')
    check(img[tap - 0x1a:tap - 0x15] == bytes.fromhex('488B4C2450'), f'{build}: rcx at the tap is that node ([rsp+0x50])')
    check(img[tap - 5:tap] == bytes.fromhex('66480F7EC2') and img[tap - 8:tap - 5] == bytes.fromhex('0F14C1'),
          f'{build}: rdx at the tap is the packed {{x, y}} (unpcklps xmm0, xmm1; movq rdx, xmm0)')
    setter = rel(img, tap)
    check(img[setter:setter + 5] == bytes.fromhex('48895170C3'),
          f'{build}: the tap\'s call ({setter:#x}) is mov [rcx+0x70], rdx; ret: it sets the node\'s position')
    br = branches(img, fn, fn + 0x2c8)
    if br is not None:
        check(not [s for s, t in br if tap < t < tap + 16],
              f'{build}: no branch lands inside the tap\'s patch range ({tap:#x}..{tap + 16:#x})')
    chest = found['ui/ChestWindow']['rva']
    calls = [m.start() for m in re.finditer(b'\xe8', img[chest:chest + 0x2400]) if rel(img, chest + m.start()) == fn]
    check(len(calls) >= 1, f'{build}: the chest window calls it ({", ".join(hex(chest + c) for c in calls)})')
    seen.append(build)
    if first is None:
        first = (image, fn, tap)

check(len(seen) >= 1, f'at least one client exe copy was here ({seen})')
# ---- 3. a changed byte turns the feature off ----
image, fn, tap = first
for at in (fn + 0x60, tap - 0x10, tap + 5):
    altered = copy.copy(image)
    b = bytearray(image.img)
    b[at] ^= 0x01
    altered.img = bytes(b)
    feats = Resolver(altered, copy.deepcopy(test_doc)).run()[2]
    check(not feats['ui.item_viewer_popup'] and feats['ui.popups'],
          f'a changed byte at {at:#x} turns ui.item_viewer_popup off and leaves ui.popups on')
print(f'item viewer sigdb: {checks} passed, 0 failed ({len(seen)} of {len(BUILDS)} client builds checked)')
