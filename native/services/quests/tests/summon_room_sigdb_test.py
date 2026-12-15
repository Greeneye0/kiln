#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The summoning menu's list grow (b335, quests.npc_summon_room) on every client build: sigdb resolves it, and the game's
code reaches it only from the summoning menu's six lists, so Kiln's hook before it touches nothing else.

For each client exe at hand (the exe-cache, then the sfi binaries; a missing one is skipped unless --require-all):
  - the feature is on, with the addresses and values below (docs/re/npc-roster.md "The summoning menu's lists");
  - quests/NpcSummonListGrow has exactly eight code references and no data reference: the grow policy's tail jump, the
    six calls of quests/NpcSummonMenuRelease (each `lea rcx, [rbp + list]` of a list the frame made), and a `ja` in a
    reserve helper that nothing references;
  - the policy is referenced once, by a `lea` (the frame storing it in its lists);
  - the two allocator helpers call the slots sigdb captured.
"""
import os
from pathlib import Path
import re
import struct
import sys

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / 'tools/sigport'))
from defs import Tree  # noqa: E402
from peimg import Image  # noqa: E402
from sigdb_check import Resolver  # noqa: E402

FEATURE = 'quests.npc_summon_room'
# build: (exe sha256, NpcSummonMenuRelease, NpcSummonListGrow, NpcSummonListAlloc, NpcSummonListFree, release strategy)
CLIENTS = {
    26404966: ('ce6fdba63e27744943b695921383a29133285d359e07671f6ca33a47e2147618', 0xc412cf, 0xd86e20, 0x886780, 0x89c520, 1),
    26430625: ('5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77', 0xc413af, 0xd86f00, 0x886860, 0x89c600, 1),
    27054636: ('9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c', 0xc4e845, 0xda0260, 0x88cc60, 0x8a2a00, 0),
    27063612: ('20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d', 0xc4e7d5, 0xda0150, 0x88cc20, 0x8a2980, 0),
    27093864: ('12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33', 0xc4edd5, 0xda07e0, 0x88cd20, 0x8a2a80, 0),
    27234833: ('598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6', 0xc4f055, 0xda0a60, 0x88d110, 0x8a2e70, 0),
}
CONSTANTS = {'quests/npcsumlist.cap': 0x10, 'quests/npcsumlist.alloc': 0x20, 'quests/npcsumlist.room': 16,
             'quests/npcsumlist.room8': 16, 'quests/npcsumlist.buf': 0x28, 'quests/npcsumlist.alloc_slot': 8,
             'quests/npcsumlist.free_slot': 0x10}


def code_refs(img, lo, hi):
    """target -> [(kind, at)] for every call/jmp/jcc rel32 and rip-relative lea in [lo, hi) (one pass per exe)."""
    text = img[lo:hi]
    out = {}
    for rx, kind_of, length in ((rb'(?=([\xe8\xe9])(....))', lambda m: 'call' if m.group(1) == b'\xe8' else 'jmp', 5),
                                (rb'(?=(\x0f[\x80-\x8f])(....))', lambda m: 'jcc', 6),
                                (rb'(?=([\x48\x4c]\x8d[\x05\x0d\x15\x1d\x25\x2d\x35\x3d])(....))', lambda m: 'lea', 7)):
        for m in re.finditer(rx, text, re.S):
            at = lo + m.start()
            out.setdefault(at + length + struct.unpack('<i', m.group(2))[0], []).append((kind_of(m), at))
    return out


def function_start(img, at):
    """The start of the int3-padded function holding `at` (the helpers here are leaf functions without padding inside)."""
    while img[at - 1] != 0xcc:
        at -= 1
    return at


def verify(build, path, doc):
    sha, release, grow, alloc_helper, free_helper, strategy = CLIENTS[build]
    image = Image(path)
    syms, consts, features = Resolver(image, doc).run()
    assert features[FEATURE], (build, [n for n in doc['features'][FEATURE]['symbols'] if not syms.get(n, {}).get('ok')])
    got = {n: syms[n]['rva'] for n in ('quests/NpcSummonMenuRelease', 'quests/NpcSummonListGrow', 'quests/NpcSummonListAlloc',
                                        'quests/NpcSummonListFree')}
    assert got == {'quests/NpcSummonMenuRelease': release, 'quests/NpcSummonListGrow': grow,
                   'quests/NpcSummonListAlloc': alloc_helper, 'quests/NpcSummonListFree': free_helper}, (build, got)
    assert syms['quests/NpcSummonMenuRelease']['source'].endswith(f'.find[{strategy}]'), (build, syms['quests/NpcSummonMenuRelease'])
    for name, value in CONSTANTS.items():
        assert consts[name]['ok'] and consts[name]['value'] == value, (build, name, consts[name])

    img = bytes(image.img)
    lo, size = image.sections['.text']
    xrefs = code_refs(img, lo, lo + size)
    refs = sorted(xrefs.get(grow, []), key=lambda r: r[1])
    kinds = [k for k, _ in refs]
    assert kinds.count('call') == 6 and kinds.count('jmp') == 1 and kinds.count('jcc') == 1 and len(refs) == 8, (build, refs)
    # the six calls are the release block's, 31 bytes apart, each after `lea rcx, [rbp + disp32]`
    calls = [at for k, at in refs if k == 'call']
    assert calls == [release + 7 + 31 * i for i in range(6)], (build, [hex(c) for c in calls])
    assert all(img[c - 7:c - 4] == b'\x48\x8d\x8d' for c in calls), build
    # no data reference (absolute pointer); 4-byte RVAs only in the function's own unwind entries (.pdata/.rdata)
    assert struct.pack('<Q', image.base + grow) not in img, build
    # the policy tail-jumps to the grow (`movzx r8d, r9b; jmp`) and is referenced once, by the frame's lea
    policy_jmp = next(at for k, at in refs if k == 'jmp')
    policy = function_start(img, policy_jmp)
    assert img[policy:policy + 4] == bytes.fromhex('45 0F B6 C8'), (build, hex(policy))
    policy_refs = xrefs.get(policy, [])
    assert [k for k, _ in policy_refs] == ['lea'] and struct.pack('<Q', image.base + policy) not in img, (build, policy_refs)
    # the reserve helper's `ja` has no reference of its own
    reserve = function_start(img, next(at for k, at in refs if k == 'jcc'))
    assert not xrefs.get(reserve) and struct.pack('<Q', image.base + reserve) not in img, (build, hex(reserve))
    # the helpers: allocate through [vtbl + 8], free through [vtbl + 0x10]
    assert img[alloc_helper + 23:alloc_helper + 27] == bytes.fromhex('41 FF 52 08'), build
    assert img[free_helper:free_helper + 10] == bytes.fromhex('48 8B 01 45 33 C0 48 FF 60 10'), build
    print(f'PASS client {build}: grow {grow:#x}, eight references (policy, six releases, unreferenced reserve)', flush=True)


def main():
    doc = Tree(ROOT / 'sigdb/symbols/client.json').doc
    gate = doc['features'][FEATURE]
    assert set(CONSTANTS) == set(gate['constants']), gate['constants']
    cache = Path(os.environ.get('KILN_GAME_EXES_CACHE', Path.home() / '.local/state/kiln/exe-cache'))
    seen = 0
    for build, entry in CLIENTS.items():
        path = cache / (entry[0] + '.exe')
        if not path.is_file():
            path = Path('/mnt/Dongus/kiln-wave/sfi/out/binaries') / f'client-{build}' / 'enshrouded.exe'
        if not path.is_file():
            if '--require-all' in sys.argv:
                raise SystemExit(f'FAIL client {build}: executable absent')
            print(f'SKIP client {build}, archived executable absent')
            continue
        verify(build, path, doc)
        seen += 1
    print(f'summon_room_sigdb_test: {seen} client build(s) checked')


if __name__ == '__main__':
    main()
