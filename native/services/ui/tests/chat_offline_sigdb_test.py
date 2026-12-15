#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Offline checks of the offline chat's sigdb definitions (feature chat.ui.offline in sigdb/symbols/client.d/chatui.json;
native/services/ui/chat_offline.cpp, lane chat-offline); no game process.

1. Every chatui name chat_offline.cpp reads is part of chat.ui.offline, and the feature names the builds it was measured
   on (qualification): Kiln moves the game's code past two of its tests, so a signature match alone never turns it on.
2. For each client exe given (KILN_CHAT_OFFLINE_EXES, paths separated by ':'; else KILN_CLIENT_EXE; read as files, never
   run): the feature resolves, every site is the instruction the hook expects (a mid hook at the dispatcher's
   `cmp byte [rax+play.online], bl` whose `je` skips the HudChatWindow call, the screen test after it, the open action's
   `cmp byte [rbp+..], 0` before `mov dl, 0x2b`, HudChatWindow's `call QueueChatMessage; test al, al`), the measured
   build's constant matches, and a changed pattern turns chat.ui.offline off without touching chat.ui.input.
"""
import hashlib
import json
import os
import re
import struct
import sys
from pathlib import Path

root = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(root / 'tools/sigport'))
from peimg import Image  # noqa: E402
from sigdb_check import Resolver  # noqa: E402

frag = json.loads((root / 'sigdb/symbols/client.d/chatui.json').read_text())
feature = frag['features']['chat.ui.offline']
gated = set(feature['symbols']) | set(feature['constants'])
code = (root / 'native/services/ui/chat_offline.cpp').read_text()
used = set(re.findall(r'"(chatui/[A-Za-z0-9_.]+)"', code))
assert used, 'chat_offline.cpp names no chatui symbol'
assert used <= gated, f'read but not gated by chat.ui.offline: {sorted(used - gated)}'
assert '"qualified/chat.ui.offline"' in code, 'chat_offline.cpp must ask for the measured-build qualification'
qual = feature.get('qualification') or {}
assert qual.get('side') == 'client' and qual.get('level') == 'static' and qual.get('builds')
for build in (27234833, 27410447):
    rows = [b for b in qual['builds'] if b['steam_build'] == build]
    assert len(rows) == 1, f'chat.ui.offline must qualify client {build} exactly once'
    sha = rows[0]['exe_sha256']
    record = json.loads((root / f'sigdb/builds/client/{sha}.json').read_text())
    assert (record['sha256'], record['steam_build']) == (sha, build)
for b in qual['builds']:
    assert re.fullmatch(r'[0-9a-f]{64}', b['exe_sha256']), b
    assert set(b.get('constants', {})) == set(feature['constants']), f'{b["exe_sha256"][:8]}: every constant measured'
# the other chat features never depend on the offline sites
for other in ('chat.ui.input', 'chat.ui.completion'):
    f = frag['features'][other]
    assert not (set(f['symbols']) | set(f['constants'])) & (gated - {'chatui/HudChatWindow'}), other

paths = [p for p in (os.environ.get('KILN_CHAT_OFFLINE_EXES') or os.environ.get('KILN_CLIENT_EXE') or '').split(':') if p]
if not paths:
    print('chat_offline_sigdb: names gated, builds listed; no client exe given, resolve checks skipped')
    sys.exit(0)

from sides import merged  # noqa: E402


def full_doc():
    """client.json with server.d and client.d composed as the deploy does (tools/sigport/sides.py), sig-only entries
    moved aside: what sigdb_check.py resolves."""
    doc = merged(str(root / 'sigdb/symbols/client.json'))
    for name in [n for n, d in doc.get('symbols', {}).items() if isinstance(d, dict) and 'sig' in d and 'find' not in d]:
        doc.setdefault('sigs', {})[name] = doc['symbols'].pop(name)['sig']
    return doc


def resolve(doc, image):
    return Resolver(image, doc).run()


checked = 0
for path in paths:
    exe = Path(path)
    image = Image(exe)
    sha = hashlib.sha256(exe.read_bytes()).hexdigest()
    doc = full_doc()
    syms, consts, feats = resolve(doc, image)
    assert feats.get('chat.ui.offline'), f'{exe}: chat.ui.offline does not resolve'
    assert feats.get('chat.ui.input') and feats.get('chat.ui.completion'), f'{exe}: the shipped chat features broke'
    def at(name):
        assert syms[name]['ok'], name
        return syms[name]['rva']

    img = image.img
    online = consts['chatui/play.online']['value']
    gate, gate_open = at('chatui/HudChatGate'), at('chatui/HudChatGateOpen')
    # cmp byte [rax+disp32], bl ; je rel8 ; movzx ecx, byte [rax+disp32]
    assert img[gate:gate + 2] == b'\x38\x98' and struct.unpack_from('<I', img, gate + 2)[0] == online, hex(gate)
    assert img[gate + 6] == 0x74 and gate_open == gate + 8 and img[gate_open:gate_open + 3] == b'\x0f\xb6\x88'
    assert struct.unpack_from('<I', img, gate_open + 3)[0] == consts['chatui/play.hud_screen']['value']
    # The open guard mirrors the dispatcher's four accepted screens, measured from the subtract/compare chain.
    for offset, name in ((9, 'first'), (14, 'step1'), (19, 'step2'), (24, 'step3')):
        assert img[gate_open + offset] == consts[f'chatui/hud.{name}']['value'], name
    skip = gate + 8 + struct.unpack_from('<b', img, gate + 7)[0]
    # the je skips the call of HudChatWindow: the call is between the screen test and the je's target
    call = img.find(b'\xe8', gate_open, skip)
    assert call > 0 and call + 5 + struct.unpack_from('<i', img, call + 1)[0] == at('chatui/HudChatWindow') and call + 5 <= skip
    op, op_open = at('chatui/ChatOpenGate'), at('chatui/ChatOpenGateOpen')
    # cmp byte [rbp+disp32], 0 ; je rel8 ; mov dl, 0x2b (HUD screen TextChat) ; mov rcx, r15 ; call
    assert img[op:op + 2] == b'\x80\xbd' and img[op + 6] == 0 and img[op + 7] == 0x74, hex(op)
    assert op_open == op + 9 and img[op_open:op_open + 2] == b'\xb2\x2b' and img[op_open + 2:op_open + 6] == b'\x49\x8b\xcf\xe8'
    send, ret = at('chatui/HudSendCall'), at('chatui/HudSendReturn')
    assert img[send] == 0xe8 and send + 5 + struct.unpack_from('<i', img, send + 1)[0] == at('emf/QueueChatMessage')
    assert ret == send + 5 and img[ret:ret + 2] == b'\x84\xc0', hex(send)
    hud = at('chatui/HudChatWindow')
    assert hud < send < hud + 8192, 'the send call is HudChatWindow\'s'
    # the measured build (qualification): this exe's constant is its build's
    entry = next((b for b in qual['builds'] if b['exe_sha256'] == sha), None)
    if entry:
        for name, want in entry['constants'].items():
            assert consts[name]['ok'] and consts[name]['value'] == want, f'{sha[:8]} {name}: {consts[name]} != {want:#x}'
        measured = f'measured build {entry.get("steam_build", sha[:8])}'
    else:
        measured = 'NOT a measured build: the feature stays off there'

    # a changed layout: the gate pattern no longer matches, so chat.ui.offline is off (never a guess), history stays
    changed = full_doc()
    for name in ('chatui/HudChatGate', 'chatui/HudChatGateOpen'):
        for f in changed['symbols'][name]['find']:
            f['pattern'] = f['pattern'].replace('38 98 {chatui/play.online:d32}', '38 99 {chatui/play.online:d32}')
    cf = resolve(changed, image)[2]
    assert not cf['chat.ui.offline'] and cf['chat.ui.input'] and cf['chat.ui.completion'], 'a missing gate must turn only chat.ui.offline off'
    changed = full_doc()
    for f in changed['symbols']['chatui/HudSendCall']['find'] + changed['symbols']['chatui/HudSendReturn']['find']:
        f['pattern'] = f['pattern'].replace('84 C0 0F 84', '84 C9 0F 84')
    cf = resolve(changed, image)[2]
    assert not cf['chat.ui.offline'] and cf['chat.ui.input'], 'a missing send site must turn only chat.ui.offline off'
    checked += 1
    print(f'chat_offline_sigdb: {exe.parent.name}/{exe.name} ({sha[:8]}): gate {gate:#x} -> {gate_open:#x}, open {op:#x} -> '
          f'{op_open:#x}, send {send:#x} -> {ret:#x}, play.online {online:#x}; {measured}')
print(f'chat_offline_sigdb: all checks passed ({checked} exe{"s" if checked != 1 else ""})')
