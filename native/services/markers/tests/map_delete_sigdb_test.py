#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Static proofs of kiln.markers' player deletes (GitHub issue 163; sigdb feature markers.map_delete in
sigdb/symbols/client.d/markers-map-delete.json; docs/re/map.md "The game's delete of a custom pin") on explicit read-only
client exes; nothing is run and no file is changed.

    python3 -I native/services/markers/tests/map_delete_sigdb_test.py [client.exe ... | --no-exe]

Without arguments it takes KILN_CLIENT_EXE and the measured clients under /mnt/Dongus/kiln-wave/sfi/out/binaries when
they exist (a missing exe is skipped). Always (no exe needed): the fragment's shape and its mid-link site contract (kiln-fptool's
texts on the four clients), the composition, and that surfaces.cpp reads the site only behind qualified/markers.map_delete. Per exe:
  1. markers.map_delete resolves; each pattern matches exactly once; the build is in the qualification and its measured
     constants are this exe's;
  2. the site: mov ebx, [r14 + custom_handle] (7 bytes, the instruction the mid emulates); call the UI command push;
     test rax, rax; je site + 17 + markers/delete.skip, which lands right after the command's fill
     (mov [rax + 0x20], ebx; mov byte [rax + 0x28], 0); the code there sets rcx and rax before it reads them, so only rbx
     carries over; nothing in the function branches into the mid's bytes;
  3. what the skipped call does: the push writes one UI command id byte, and the only call of pins/Remove takes the
     command's +0x20 (the handle the site fills) on the branch where +0x28 (the create flag the site clears) is 0.
"""
import copy
import hashlib
import importlib.util
import json
import os
import re
import struct
import sys
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / 'tools/sigport'))
from peimg import Image  # noqa: E402
from sides import compose, merged  # noqa: E402
from sigdb_check import Resolver, parse  # noqa: E402

BIN = Path('/mnt/Dongus/kiln-wave/sfi/out/binaries')
KNOWN = {'5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77': 26430625,
         '9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c': 27054636,
         '20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d': 27063612,
         '12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33': 27093864,
         '598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6': 27234833,
         '189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478': 27410447}
FEATURE = 'markers.map_delete'
FRAGMENT = ROOT / 'sigdb/symbols/client.d/markers-map-delete.json'
checks = 0


def check(ok, text):
    global checks
    checks += 1
    if not ok:
        raise AssertionError(text)
    print('PASS ' + text, flush=True)


def helpers():
    """pdata, root_of, chunks and calls_to of native/core/tests/map_control_sigdb_test.py (it runs on import only with exes)"""
    spec = importlib.util.spec_from_file_location('mct', ROOT / 'native/core/tests/map_control_sigdb_test.py')
    src = Path(spec.origin).read_text()
    ns = {'struct': struct}
    for name in ('pdata', 'root_of', 'chunks', 'calls_to'):
        m = re.search(rf'^def {name}\(.*?(?=^def |^exes = )', src, re.S | re.M)
        exec(m.group(0), ns)  # noqa: S102 - the repo's own test helpers
    return ns


# ---- no exe needed ----------------------------------------------------------------------------------------------------
doc = json.loads(FRAGMENT.read_text())
check(doc['side'] == 'client' and 'extends' not in doc, 'a client-only definition (no server twin)')
feat = doc['features'][FEATURE]
check(sorted(feat['symbols']) == ['@markers/CustomPins.handle', 'markers/MapDeleteRead'] and
      sorted(feat['constants']) == ['markers/delete.skip', 'markers/entry.custom_handle'],
      'markers.map_delete names its site, its second vote and both constants')
site = doc['symbols']['markers/MapDeleteRead'].get('site', {})
check(site.get('reads') == {'r14': ['mov r14, qword [rdx+?]']} and
      site.get('writes') == {'rbx': ['kill: mov ebx, dword [r14+?]']},
      'the mid-link site contract: the handler reads r14 (the context target) and writes rbx (the site\'s own mov kills it)')
check(doc['constants']['markers/entry.custom_handle'].get('min_votes') == 2,
      'the handle offset is captured from the game\'s reader and its writer, and both must agree')
q = feat['qualification']
check(q['side'] == 'client' and q['level'] == 'static' and sorted(b['steam_build'] for b in q['builds']) ==
      sorted(KNOWN.values()) and all(b['exe_sha256'] in KNOWN and KNOWN[b['exe_sha256']] == b['steam_build']
                                     for b in q['builds']),
      'qualified on the four measured clients (static), each SHA its build')
check(FEATURE in merged(ROOT / 'sigdb/symbols/client.json')['features'] and
      FEATURE not in merged(ROOT / 'sigdb/symbols/server.json').get('features', {}),
      'the feature is in the client composition, not the server\'s')
surf = (ROOT / 'native/services/markers/surfaces.cpp').read_text()
check('"qualified/markers.map_delete"' in surf and '"markers/MapDeleteRead"' in surf and
      '"markers/entry.custom_handle"' in surf and '"markers/delete.skip"' in surf,
      'kiln-markers reads the Remove site only behind qualified/markers.map_delete')
used = set(re.findall(r'"(markers/(?:MapDeleteRead|entry\.custom_handle|delete\.skip))"', surf))
check(used == {'markers/MapDeleteRead', 'markers/entry.custom_handle', 'markers/delete.skip'},
      'and every name of it that surfaces.cpp reads is the feature\'s')


def run(exe, h):
    raw = Path(exe).read_bytes()
    sha = hashlib.sha256(raw).hexdigest()
    build = KNOWN.get(sha)
    if not build:
        print(f'map delete sigdb: {exe} is not a measured client ({sha[:8]}): skipped')
        return
    print(f'---- client {build} ({sha[:8]})')
    image = Image(exe)
    img = image.img
    md = Cs(CS_ARCH_X86, CS_MODE_64)
    md.detail = True
    funcs = h['pdata'](raw, image)
    every = {'symbols': {}, 'constants': {}, 'features': {}}
    for _, d, _ in compose('client'):
        for k in ('symbols', 'constants', 'features'):
            every[k].update(copy.deepcopy(d.get(k, {})))
    found, consts, feats = Resolver(image, copy.deepcopy(every)).run()
    check(feats.get(FEATURE), f'{build}: {FEATURE} resolves')
    for name, sym in doc['symbols'].items():
        for st in sym['find']:
            rx, _, _ = parse(st['pattern'])
            hits, i = 0, image.text_va
            while True:
                m = rx.search(img, i, image.text_va + len(image.text))
                if not m:
                    break
                hits += 1
                i = m.start() + 1
            check(hits == 1, f'{build}: {name}\'s pattern matches exactly once ({hits})')
    b = next((b for b in q['builds'] if b['exe_sha256'] == sha), None)
    check(b is not None and b['steam_build'] == build, f'{build}: {FEATURE} is qualified for this build')
    for n, v in b['constants'].items():
        check(consts[n]['value'] == v, f'{build}: the measured {n} = {v} is this exe\'s')
    handle, skip = consts['markers/entry.custom_handle']['value'], consts['markers/delete.skip']['value']
    entry = consts['markers/entry.size']['value']
    check(0 <= handle and handle + 4 <= entry, f'{build}: the handle (+{handle:#x}) lies inside the map entry ({entry:#x} bytes)')

    # 2. the site and the branch the mid takes
    site = found['markers/MapDeleteRead']['rva']
    ins = list(md.disasm(img[site:site + 64], site))
    i0, i1, i2, i3, i4, i5, i6 = ins[:7]
    check(i0.size == 7 and i0.mnemonic == 'mov' and i0.op_str == f'ebx, dword ptr [r14 + {handle:#x}]',
          f'{build}: the site is {i0.mnemonic} {i0.op_str} (7 bytes: the mid\'s jump fits in it)')
    check(i1.mnemonic == 'call' and i2.mnemonic == 'test' and i2.op_str == 'rax, rax' and i3.mnemonic == 'je',
          f'{build}: then call the UI command push, test rax, rax, je')
    target = site + 17 + skip
    check(i3.address + i3.size == site + 17 and i3.operands[0].imm == target and i6.address == target,
          f'{build}: the je ends at site + 17 and lands at {target:#x}, right after the fill (site + 17 + skip)')
    check(i4.op_str == 'dword ptr [rax + 0x20], ebx' and i5.op_str == 'byte ptr [rax + 0x28], 0',
          f'{build}: the skipped fill is the handle at +0x20 and the create flag 0 at +0x28')
    t = list(md.disasm(img[target:target + 48], target))
    check(t[0].mnemonic == 'mov' and t[0].op_str.startswith('rcx, qword ptr [rip + ') and t[1].mnemonic == 'lea' and
          t[2].mnemonic == 'mov' and t[2].op_str == 'rax, qword ptr [rcx + 0xc8]',
          f'{build}: at the landing rcx and rax are set before they are read (rbx is the only register carried over)')
    root = h['root_of'](funcs, img, site)[0]
    into = []
    for cb, ce, _ in h['chunks'](funcs, img, root):
        for x in md.disasm(img[cb:ce], cb):
            if (x.mnemonic.startswith('j') or x.mnemonic == 'call') and x.operands and x.operands[0].type == X86_OP_IMM:
                if site < x.operands[0].imm < site + 7:
                    into.append(hex(x.address))
    check(not into, f'{build}: nothing in the map input handler {root:#x} branches into the site\'s 7 bytes {into}')

    # 3. what the skipped call does
    push = i1.operands[0].imm
    ids = [x for x in md.disasm(img[push:push + 0x80], push)
           if x.mnemonic == 'mov' and x.op_str.startswith('byte ptr [rdi], ')]
    check(len(ids) == 1, f'{build}: the push {push:#x} writes one UI command id ({ids[0].op_str if ids else "none"})')
    remove = found['pins/Remove']['rva']
    calls = h['calls_to'](image, remove)
    check(len(calls) == 1, f'{build}: pins/Remove {remove:#x} has one call (the UI command handler) {[hex(c) for c in calls]}')
    before = list(md.disasm(img[calls[0] - 0x60:calls[0] + 5], calls[0] - 0x60))
    before = [x for x in before if x.address <= calls[0]]
    reg = re.match(r'(r[a-z0-9]+)', before[-3].op_str.split('[', 1)[1]) if '[' in before[-3].op_str else None
    base = reg.group(1) if reg else '?'
    check(before[-3].op_str == f'edx, dword ptr [{base} + 0x20]' and before[-1].address == calls[0],
          f'{build}: pins/Remove takes the command\'s +0x20 as its handle ({before[-3].op_str})')
    flag = [x for x in before if x.mnemonic == 'cmp' and x.op_str == f'byte ptr [{base} + 0x28], 0']
    jumps = [x for x in before if x.mnemonic == 'je' and x.operands[0].imm == before[-3].address]
    check(flag and jumps, f'{build}: on the branch where the command\'s +0x28 (create) is 0')


exes = [] if sys.argv[1:] == ['--no-exe'] else sys.argv[1:] or [
    p for p in [os.environ.get('KILN_CLIENT_EXE')] +
    [str(BIN / f'client-{b}/enshrouded.exe') for b in (26430625, 27054636, 27063612, 27093864, 27234833, 27410447)] if p and Path(p).is_file()]
if not exes:
    print(f'map delete sigdb: {checks} passed; no client exe, the per-build checks skipped')
    sys.exit(0)
from capstone import CS_ARCH_X86, CS_MODE_64, Cs  # noqa: E402
from capstone.x86 import X86_OP_IMM  # noqa: E402
hs = helpers()
seen = set()
for exe in exes:
    if exe in seen:
        continue
    seen.add(exe)
    run(exe, hs)
print(f'map delete sigdb: {checks} passed, 0 failed')
