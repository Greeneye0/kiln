#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Check symbols and data flow on archived dedicated server executables. Never execute the game."""
import hashlib
import os
from pathlib import Path
import struct
import sys

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / 'tools/sigport'))
from defs import Tree
from peimg import Image
from sigdb_check import Resolver

PREFIX = 'characters/'
FEATURE = 'characters.server'
NAMES = ['StartUpload', 'Reassemble', 'ParseUpload', 'WriteReply', 'SendReply', 'DecodeEntity',
         'SelectSpawn', 'SpawnScene', 'SpawnTransform']
OLD = [0x70cfd0, 0x713f60, 0x714540, 0x6fcee0, 0x73ad80, 0x412770, 0x7aded0, 0x64efe0, 0x7aebf0, 0x73b750]
EXPECTED = {
    26404334: OLD,
    26430253: OLD,
    27054986: [0x713240, 0x71a330, 0x71a910, 0x702ed0, 0x741560, 0x416060, 0x7b7da0, 0x652bd0, 0x7b8ac0, 0x741f30],
    27094742: [0x7135f0, 0x71a6e0, 0x71acc0, 0x703280, 0x741910, 0x416060, 0x7b8330, 0x652d70, 0x7b9050, 0x7422e0],
    27235125: [0x713480, 0x71a570, 0x71ab50, 0x703110, 0x7417a0, 0x416070, 0x7b81c0, 0x652cf0, 0x7b8ee0, 0x742170],
}
FIELDS = {'labbot/save.handle': 8, 'labbot/save.state': 12, 'labbot/save.version': 0x104,
          'labbot/save.final': 0xf9, 'labbot/save.upload': 0x110, 'players/rec.stride': 0x148,
          'players/rec.count': 16, 'players/rec.account': 0x48, 'players/rec.name': 0x20,
          'characters/rec.character': 0x50, 'characters/rec.is_new': 0x140,
          'characters/rec.spawn': 0x14, 'characters/gs.state': 0x20, 'characters/state.flags': 0x70,
          'characters/gs.world': 0x1d0}


def verify(build, path, qualification, doc):
    assert hashlib.sha256(path.read_bytes()).hexdigest() == qualification['exe_sha256'], path
    image = Image(path)
    syms, consts, features = Resolver(image, doc).run()
    gate = doc['features'][FEATURE]
    missing = [n for n in gate['symbols'] if not syms.get(n, {}).get('ok')]
    assert not missing, (build, missing)
    for key, value in (FIELDS | qualification['constants']).items():
        assert consts[key]['ok'] and consts[key]['value'] == value, (build, key, consts[key])
    assert features[FEATURE], (build, FEATURE)
    names = [PREFIX + n for n in NAMES] + ['saves/PublishCharacters']
    for name, expected in zip(names, EXPECTED[build]):
        assert syms[name]['rva'] == expected, (build, name, hex(syms[name]['rva']))
    # Both the compressed and plain fallback paths call the same serializer. The game
    # publishes state 3 only after computing FNV on that output, and state 5 only on final ack.
    img = image.img
    worker = img.find(bytes.fromhex('0F B6 43 14 80 39 02 88 83 F9 00 00 00 0F 94 C0'))
    assert worker > 0
    writer = syms[PREFIX + 'WriteReply']['rva']
    call = lambda pos: pos + 5 + struct.unpack_from('<i', img, pos + 1)[0]
    calls = [pos for pos in range(worker, worker + 640) if img[pos] == 0xe8 and call(pos) == writer]
    assert len(calls) == 2, (build, calls)
    assert bytes.fromhex('48 8B 83 20 01 00 00') in img[worker:calls[0]], build  # outbound capacity
    for pos in calls:
        assert bytes.fromhex('44 8B 83 04 01 00 00') in img[pos - 24:pos], (build, pos)  # slot version
    tail = img[calls[-1]:calls[-1] + 224]
    assert bytes.fromhex('69 C1 93 01 00 01') in tail and bytes.fromhex('C6 43 0C 03') in tail, build
    ack = img.find(bytes.fromhex('8B 45 77 39 87 04 01 00 00'), syms[PREFIX + 'Reassemble']['rva'])
    assert ack > 0
    assert bytes.fromhex('C6 47 0C 05') in img[ack:ack + 128], build
    # The parser fills the entity and both complete knowledge arrays. The reply
    # writer consumes the same fields when mode=2, rather than the dirty subsets.
    parse = syms[PREFIX + 'ParseUpload']['rva']
    # The inversion moved into the parser on 27235125. Verify both sides of the return.
    receive = syms[PREFIX + 'Reassemble']['rva']
    if build == 27235125:
        result = '44 39 A5 D8 00 01 00 45 88 27 0F 94 C0 41 88 47 08'
        use = '88 45 9F'
    else:
        result = '0F B6 85 D8 00 01 00 41 88 47 08'
        use = '0F 94 45 9F'
    assert bytes.fromhex(result) in img[parse:parse + 1664], (build, 'parser result')
    use += ' 8B 4D 9F F2 0F 11 87 44 01 00 00 89 8F 4C 01 00 00'
    assert bytes.fromhex(use) in img[receive:receive + 1344], (build, 'has entity')
    for pattern in ['49 8B 55 18', '48 8B 96 A0 00 00 00', '48 8B 96 C8 00 00 00', '3D F8 2A 00 00']:
        assert bytes.fromhex(pattern) in img[parse:parse + 1584], (build, pattern)
    for pattern in ['48 8B 57 18', '48 8B 97 A0 00 00 00', '48 8B 97 C8 00 00 00']:
        assert bytes.fromhex(pattern) in img[writer:writer + 560], (build, pattern)
    print(f'PASS server {build} — complete transport, upload, final ack and both reply writers', flush=True)


def main():
    defs = ROOT / 'sigdb/symbols'
    assert FEATURE not in Tree(defs / 'client.json').doc['features']
    doc = Tree(defs / 'server.json').doc
    gate = doc['features'][FEATURE]
    assert all(PREFIX + name in gate['symbols'] for name in NAMES)
    assert set(FIELDS).issubset(gate['constants'])
    for name in ('VerifiedUpload', 'FinalRequest', 'MarkFinal', 'FinalAck', 'ReplyFields'):
        assert '@characters/' + name in gate['symbols']
    builds = gate['qualification']['builds']
    assert {b['steam_build'] for b in builds} == set(EXPECTED)
    cache = Path(os.environ.get('KILN_GAME_EXES_CACHE', Path.home() / '.local/state/kiln/exe-cache'))
    for entry in builds:
        build = entry['steam_build']
        path = cache / (entry['exe_sha256'] + '.exe')
        if not path.is_file():
            path = Path('/mnt/Dongus/kiln-wave/sfi/out/binaries') / f'server-{build}' / 'enshrouded_server.exe'
        if not path.is_file() and '--require-all' not in sys.argv:
            print(f'SKIP server {build}, archived executable absent')
            continue
        verify(build, path, entry, doc)


if __name__ == '__main__':
    main()
