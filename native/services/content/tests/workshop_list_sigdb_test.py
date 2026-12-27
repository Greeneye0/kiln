#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The game's list of workshop records (content.workshop_list) on every client build: sigdb resolves its accessor, and the
game's readers of it are the ones Kiln's appended records were written for (docs/re/content.md section 7).

For each client exe at hand (the exe-cache, then the sfi binaries; a missing one is skipped unless --require-all):
  - content/WorkshopAll is where it is expected, a function of its own, called seven times and otherwise unreferenced;
  - every caller passes the same registry field, or (the program unlocked_recipes_ui) its own argument;
  - four callers scan 0x38-byte records for workshopId (+0x14) and take the item (+0x1c), the first match: the recipe
    requirements among them, whose miss is the empty picture;
  - unlocked_recipes_ui's walk leaves out a record with ignoreInJournalUi (+1) set, as Kiln's records have it.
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

FEATURE, SYMBOL = 'content.workshop_list', 'content/WorkshopAll'
# build: (exe sha256, content/WorkshopAll)
CLIENTS = {
    26404966: ('ce6fdba63e27744943b695921383a29133285d359e07671f6ca33a47e2147618', 0xe9fc50),
    26430625: ('5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77', 0xe9fd30),
    27054636: ('9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c', 0xebf830),
    27063612: ('20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d', 0xec0310),
    27093864: ('12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33', 0xec09a0),
    27234833: ('598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6', 0xec0cd0),
    27410447: ('189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478', 0xec0da0),
}
REGISTRY = re.compile(rb'\x48\x8b\x92(....)\x48\x8d\x4c\x24.\xe8$|\x48\x8b\x92(....)\x48\x8d\x4d.\xe8$', re.S)
# cmp dword ptr [rax or rcx + 0x14], (r32 or imm32), a jump, and later mov eax/ecx, [record + 0x1c]
SCAN = re.compile(rb'\x83[\xc0\xc1]\x38')
MATCH = re.compile(rb'(?:\x44\x39[\x40\x41]|\x39[\x50\x51]|\x81[\x78\x79])\x14', re.S)
ITEM = re.compile(rb'\x8b[\x40\x48\x49\x41]\x1c')
JOURNAL = re.compile(rb'\x41?\x80\x7c.\x01\x00\x75')


def verify(build, path, doc):
    sha, want = CLIENTS[build]
    image = Image(path)
    syms, _, features = Resolver(image, doc).run()
    assert features[FEATURE], (build, syms.get(SYMBOL))
    at = syms[SYMBOL]['rva']
    assert at == want, (build, hex(at))
    img = bytes(image.img)
    assert img[at - 1] == 0xcc, (build, 'not a function start')
    lo, size = image.sections['.text']
    refs = [lo + m.start() for m in re.finditer(rb'(?=[\xe8\xe9](....))', img[lo:lo + size], re.S)
            if lo + m.start() + 5 + struct.unpack('<i', m.group(1))[0] == at]
    assert len(refs) == 7 and all(img[a] == 0xe8 for a in refs), (build, [hex(a) for a in refs])
    assert struct.pack('<Q', image.base + at) not in img, (build, 'a data reference')
    fields, scans = set(), []
    for a in refs:
        m = REGISTRY.search(img, a - 24, a + 1)
        if m:
            fields.add(m.group(1) or m.group(2))
        if SCAN.search(img, a, a + 72) and MATCH.search(img, a, a + 72):
            assert ITEM.search(img, a, a + 260), (build, hex(a), 'no item taken')
            scans.append(a)
    assert len(fields) == 1, (build, fields)
    assert len(scans) == 4, (build, [hex(a) for a in scans])
    walk = min(refs)  # unlocked_recipes_ui, the only caller outside the UI's code
    assert JOURNAL.search(img, walk, walk + 0x800), (build, hex(walk), 'no ignoreInJournalUi test')
    print(f'PASS client {build}: {SYMBOL} {at:#x}, 7 callers, 4 scans for an item', flush=True)


def main():
    doc = Tree(ROOT / 'sigdb/symbols/client.json').doc
    cache = Path(os.environ.get('KILN_GAME_EXES_CACHE', Path.home() / '.local/state/kiln/exe-cache'))
    seen = 0
    for build, (sha, _) in CLIENTS.items():
        path = cache / (sha + '.exe')
        if not path.is_file():
            path = Path('/mnt/Dongus/kiln-wave/sfi/out/binaries') / f'client-{build}' / 'enshrouded.exe'
        if not path.is_file():
            if '--require-all' in sys.argv:
                raise SystemExit(f'FAIL client {build}: executable absent')
            print(f'SKIP client {build}, archived executable absent')
            continue
        verify(build, path, doc)
        seen += 1
    print(f'workshop_list_sigdb_test: {seen} client build(s) checked')


if __name__ == '__main__':
    main()
