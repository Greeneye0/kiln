#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The journal's list grow (quests.npc_directory_room) on every client build: sigdb resolves it, and the game's code reaches
it only for the two journal lists, so Kiln's hook before it touches nothing else.

For each client exe at hand (the exe-cache, then the sfi binaries; a missing one is skipped unless --require-all):
  - the feature is on, with the addresses and values below (docs/re/npc-roster.md "The journal's lists");
  - quests/NpcDirectoryListGrow has exactly three code references and no data reference: the grow callback's tail jump,
    the NPC Directory page's release (`lea rcx, [rbp + list]; xor edx, edx; call`) and a `ja` in a reserve helper that
    nothing references;
  - the callback is referenced exactly twice, each by a `lea` that stores it in a list set up with room for 64: the
    page's and the document browser's;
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

FEATURE = 'quests.npc_directory_room'
SYMBOLS = ('quests/NpcDirectoryListSetup', 'quests/NpcDirectoryListPolicy', 'quests/NpcDirectoryListGrow',
           'quests/NpcDirectoryListAlloc', 'quests/NpcDirectoryListFree')
# build: (exe sha256, then the five symbols above)
CLIENTS = {
    26404966: ('ce6fdba63e27744943b695921383a29133285d359e07671f6ca33a47e2147618', 0xc4609b, 0xb2e9b0, 0xd82680, 0x886780, 0x89c520),
    26430625: ('5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77', 0xc4617b, 0xb2ea90, 0xd82760, 0x886860, 0x89c600),
    27054636: ('9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c', 0xc538ef, 0xb34f90, 0xd9bac0, 0x88cc60, 0x8a2a00),
    27063612: ('20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d', 0xc5387f, 0xb34f30, 0xd9b9b0, 0x88cc20, 0x8a2980),
    27093864: ('12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33', 0xc53e7f, 0xb35480, 0xd9c040, 0x88cd20, 0x8a2a80),
    27234833: ('598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6', 0xc540ff, 0xb356f0, 0xd9c2c0, 0x88d110, 0x8a2e70),
    27410447: ('189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478', 0xc541cf, 0xb357c0, 0xd9c390, 0x88d1a0, 0x8a2f00),
}
CONSTANTS = {'quests/npcdirlist.cap': 0x10, 'quests/npcdirlist.alloc': 0x20, 'quests/npcdirlist.room': 64,
             'quests/npcdirlist.room8': 64, 'quests/npcdirlist.buf': 0x28, 'quests/npcdirlist.alloc_slot': 8,
             'quests/npcdirlist.free_slot': 0x10}
# `mov qword [rbp + list + 0x10], 64`: the capacity of a list set up with the callback
ROOM_64 = re.compile(rb'\x48\xc7\x85..\x00\x00\x40\x00\x00\x00', re.S)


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
    """The start of the int3-padded function holding `at` (the helper here is a leaf function without padding inside)."""
    while img[at - 1] != 0xcc:
        at -= 1
    return at


def verify(build, path, doc):
    sha, *want = CLIENTS[build]
    image = Image(path)
    syms, consts, features = Resolver(image, doc).run()
    assert features[FEATURE], (build, [n for n in doc['features'][FEATURE]['symbols'] if not syms.get(n, {}).get('ok')])
    got = [syms[n]['rva'] for n in SYMBOLS]
    assert got == want, (build, [hex(a) for a in got])
    for name, value in CONSTANTS.items():
        assert consts[name]['ok'] and consts[name]['value'] == value, (build, name, consts[name])
    setup, policy, grow, alloc_helper, free_helper = want

    img = bytes(image.img)
    lo, size = image.sections['.text']
    xrefs = code_refs(img, lo, lo + size)
    refs = sorted(xrefs.get(grow, []), key=lambda r: r[1])
    assert sorted(k for k, _ in refs) == ['call', 'jcc', 'jmp'], (build, refs)
    jump = next(at for k, at in refs if k == 'jmp')
    assert policy < jump < policy + 80, (build, hex(jump))
    release = next(at for k, at in refs if k == 'call')
    assert img[release - 12:release - 6] == b'\x45\x33\xc0\x48\x8d\x8d' and img[release - 2:release] == b'\x33\xd2', (build, hex(release))
    reserve = function_start(img, next(at for k, at in refs if k == 'jcc'))
    assert not xrefs.get(reserve) and struct.pack('<Q', image.base + reserve) not in img, (build, hex(reserve))
    stores = sorted(xrefs.get(policy, []), key=lambda r: r[1])
    assert [k for k, _ in stores] == ['lea', 'lea'], (build, stores)
    assert stores[0][1] == setup + 14, (build, stores)
    for _, at in stores:
        assert ROOM_64.search(img, at + 7, at + 48), (build, 'no room for 64 after', hex(at))
    for target in (grow, policy):
        assert struct.pack('<Q', image.base + target) not in img, (build, 'a data reference', hex(target))
    # the helpers: allocate through [vtbl + 8], free through [vtbl + 0x10]
    assert img[alloc_helper + 23:alloc_helper + 27] == bytes.fromhex('41 FF 52 08'), build
    assert img[free_helper:free_helper + 10] == bytes.fromhex('48 8B 01 45 33 C0 48 FF 60 10'), build
    print(f'PASS client {build}: grow {grow:#x}, three references (the callback, the page\'s release, unreferenced reserve), two lists of 64', flush=True)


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
    print(f'directory_room_sigdb_test: {seen} client build(s) checked')


if __name__ == '__main__':
    main()
