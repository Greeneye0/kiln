#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The joined client's journal reads (0.2.0-dev.33.18, kiln#329, feature quests.local_journal) on every client build:
sigdb resolves the client's own journal query and its knowledge version, at the addresses below, and nothing else.

For each client exe at hand (the exe-cache, then the sfi binaries; a missing one is skipped unless --require-all):
  - the feature is on, quests/LocalQueryEval and quests/LocalKnowledgeVersion at the addresses below (27234833 and
    27410447 are the addresses Embervale Minimap's MIT source pins, proven live there);
  - each pattern matches once in .text;
  - the wrapper loads the client knowledge copy's two fields (+8, +0x10), passes the opts pointer through as the
    evaluator's sixth argument and returns the out pointer;
  - the game calls the wrapper from its own UI code (three or more call sites), so the function is the one the
    journal and quest pages use;
  - the hosting world's evaluator (quests/QueryEval) is a different function: the joined client's knowledge copy is
    asked through its own code path.
Nothing is run and no file is changed.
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
from sigdb_check import Resolver, parse  # noqa: E402

FEATURE = 'quests.local_journal'
# build: (exe sha256, LocalQueryEval, LocalKnowledgeVersion)
CLIENTS = {
    26404966: ('ce6fdba63e27744943b695921383a29133285d359e07671f6ca33a47e2147618', 0xf0a940, 0xf08fc0),
    26430625: ('5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77', 0xf0aa20, 0xf090a0),
    27054636: ('9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c', 0xf2a4e0, 0xf28b60),
    27063612: ('20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d', 0xf2afc0, 0xf29640),
    27093864: ('12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33', 0xf2b670, 0xf29cf0),
    27234833: ('598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6', 0xf2b9a0, 0xf2a020),
    27410447: ('189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478', 0xf2ba70, 0xf2a0f0),
}
SYMBOLS = ('quests/LocalQueryEval', 'quests/LocalKnowledgeVersion')


def count(image, pattern):
    rx, _, _ = parse(pattern)
    lo, size = image.sections['.text']
    return sum(1 for _ in rx.finditer(bytes(image.img[lo:lo + size])))


def calls_to(img, lo, hi, target):
    out = []
    for m in re.finditer(rb'(?=\xe8(....))', img[lo:hi], re.S):
        at = lo + m.start()
        if at + 5 + struct.unpack('<i', m.group(1))[0] == target:
            out.append(at)
    return out


def verify(build, path, doc):
    _, query, version = CLIENTS[build]
    image = Image(path)
    syms, _, features = Resolver(image, doc).run()
    assert features[FEATURE], (build, [n for n in SYMBOLS if not syms.get(n, {}).get('ok')])
    got = {n: syms[n]['rva'] for n in SYMBOLS}
    assert got == {'quests/LocalQueryEval': query, 'quests/LocalKnowledgeVersion': version}, (build, got)
    for name in SYMBOLS:
        for f in doc['symbols'][name]['find']:
            assert count(image, f['pattern']) == 1, (build, name)
    img = bytes(image.img)
    # wrapper: mov [rsp+28],r9 (opts as the 6th argument); mov r8,[rdx+8]; mov rdx,[rdx+10]; mov rax,rbx; ret
    assert img[query + 15:query + 20] == bytes.fromhex('4C 89 4C 24 28'), build
    assert img[query + 23:query + 31] == bytes.fromhex('4C 8B 42 08 48 8B 52 10'), build
    assert img[query + 40:query + 48] == bytes.fromhex('48 8B C3 48 83 C4 30 5B'), build
    lo, size = image.sections['.text']
    callers = calls_to(img, lo, lo + size, query)
    assert len(callers) >= 3, (build, [hex(c) for c in callers])
    hosting = syms.get('quests/QueryEval', {})
    assert hosting.get('ok') and hosting['rva'] != query, (build, hosting)
    print(f'PASS client {build}: LocalQueryEval {query:#x} ({len(callers)} game calls), '
          f'LocalKnowledgeVersion {version:#x}, hosting QueryEval {hosting["rva"]:#x}', flush=True)


def main():
    doc = Tree(ROOT / 'sigdb/symbols/client.json').doc
    assert doc['features'][FEATURE]['symbols'] == list(SYMBOLS), doc['features'][FEATURE]
    assert FEATURE not in Tree(ROOT / 'sigdb/symbols/server.json').doc['features'], 'client-only feature'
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
    print(f'local_journal_sigdb_test: {seen} client build(s) checked')


if __name__ == '__main__':
    main()
