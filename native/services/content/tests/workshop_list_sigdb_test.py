#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The game's list of workshop records (content.workshop_list) on every client build: sigdb resolves its accessor, and the
game's readers of it are the ones Kiln's appended records were written for (docs/re/content.md section 7).

For each client exe at hand (the exe-cache, then the sfi binaries; a missing one is skipped unless --require-all):
  - the reflected record has the expected stride, alignment and fields;
  - content/WorkshopAll is where expected, with seven direct calls and no jump or absolute pointer to it;
  - every caller passes the same registry field, or (the program unlocked_recipes_ui) its own argument;
  - four callers scan 0x38-byte records for workshopId (+0x14) and take the item (+0x1c), the first match: the recipe
    requirements among them, whose miss is the empty picture;
  - two scans test the three upgrade masks, and unlocked_recipes_ui skips records with ignoreInJournalUi set.
"""
import os
from pathlib import Path
import re
import struct
import sys

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / 'tools/sigport'))
sys.path.insert(0, str(ROOT / 'tools/kfc'))
from kfc.refl import TypeDb  # noqa: E402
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
    db = TypeDb.from_exe(path, cache=False)
    assert db.dump['exe_sha256'] == sha, (build, 'wrong image')
    rec = db.get('keen::WorkshopResource')
    assert (rec['size'], rec['align']) == (0x38, 4), (build, rec)
    assert {f['name']: f['offset'] for f in rec['fields']} == {
        'isNpc': 0, 'ignoreInJournalUi': 1, 'workshopGuid': 4, 'workshopId': 0x14, 'name': 0x18,
        'item': 0x1c, 'itemRef': 0x20, 'upgradeItemCategories': 0x30, 'upgradeWeaponTypes': 0x34,
        'upgradeItemClassAlignments': 0x36,
    }, (build, rec)
    assert db.get('keen::ItemReference')['size'] == 16, build
    del db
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
    walk = refs[0]  # unlocked_recipes_ui, the only caller outside the UI's code
    fields, scans = set(), []
    for a in refs[1:]:
        m = REGISTRY.search(img, a - 24, a + 1)
        assert m, (build, hex(a), 'no registry field')
        fields.add(m.group(1) or m.group(2))
        if SCAN.search(img, a, a + 72) and MATCH.search(img, a, a + 72):
            assert ITEM.search(img, a, a + 260), (build, hex(a), 'no item taken')
            scans.append(a)
        else:
            # The two upgrade scans walk to data + count * 0x38 and take the first matching workshopId.
            body = img[a:a + 224]
            for op in (b'\x8b\x42\x30', b'\x0f\xb7\x42\x34', b'\x84\x42\x36', b'\x48\x83\xc2\x38', b'\x8b\x42\x14'):
                assert op in body, (build, hex(a), 'upgrade scan', op.hex())
    assert len(fields) == 1, (build, fields)
    assert len(scans) == 4, (build, [hex(a) for a in scans])
    assert JOURNAL.search(img, walk, walk + 0x800), (build, hex(walk), 'no ignoreInJournalUi test')
    print(f'PASS client {build}: {SYMBOL} {at:#x}, 56 B align 4, 4 item scans, 2 upgrade scans, journal walk', flush=True)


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
