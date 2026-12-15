#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Check symbols and data flow on archived dedicated server executables. Never execute the game."""
import hashlib
import os
from pathlib import Path
import re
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
    27410843: [0x7134e0, 0x71a5d0, 0x71abb0, 0x703170, 0x741800, 0x4160c0, 0x7b8220, 0x652d50, 0x7b8f40, 0x7421d0],
}
FIELDS = {'labbot/save.handle': 8, 'labbot/save.state': 12, 'labbot/save.version': 0x104,
          'labbot/save.final': 0xf9, 'labbot/save.upload': 0x110, 'players/rec.stride': 0x148,
          'players/rec.count': 16, 'players/rec.account': 0x48, 'players/rec.name': 0x20,
          'characters/rec.character': 0x50, 'characters/rec.is_new': 0x140,
          'characters/rec.spawn': 0x14, 'characters/gs.state': 0x20, 'characters/state.flags': 0x70,
          'characters/gs.world': 0x1d0}


# Planner caller, planner, player half, message builder. The two older builds differ here.
KNOWLEDGE = {
    26404334: (0x7befac, 0x99fa10, 0x9a4c40, 0x9a2400),
    26430253: (0x7befac, 0x99fa00, 0x9a4c30, 0x9a23f0),
    27054986: (0x7c93ec, 0x9b1390, 0x9b65c0, 0x9b3d80),
    27094742: (0x7c997c, 0x9b1920, 0x9b6b50, 0x9b4310),
    27235125: (0x7c980c, 0x9b17b0, 0x9b69e0, 0x9b41a0),
    27410843: (0x7c986c, 0x9b1990, 0x9b6bc0, 0x9b4380),
}
KNOWLEDGE_FIELDS = {
    'characters/knowledge.stride': 0x110, 'characters/knowledge.base': 0x10,
    'characters/knowledge.ready': 0xe, 'characters/knowledge.full': 0x12,
    'players/know.single': 0xd2, 'players/know.blocks': 0x98,
    'players/know.block_stride': 0x90, 'players/know.block_valid': 0x8a,
}


def verify_knowledge(build, img, syms, call):
    caller, plan, player, builder = KNOWLEDGE[build]
    assert syms[PREFIX + 'PlanKnowledge']['rva'] == plan, build
    assert syms[PREFIX + 'PlanPlayerKnowledge']['rva'] == player, build
    # The caller passes the full player record handle in r8d. Only the planner masks it.
    assert img[caller - 9:caller + 1] == bytes.fromhex('45 8B 06 48 8B D0 49 8B CC E8'), build
    assert call(caller) == plan and img[plan + 0x4a] == 0xe9 and call(plan + 0x4a) == player, build
    # With a valid block, the +0x12 request bypasses the delta path, sets the clear
    # marker at +0x91, then enumerates the complete block including the empty case.
    assert img[player + 0x8e:player + 0x98] == bytes.fromhex('44 38 6E 12 0F 85 DF 00 00 00'), build
    assert img[player + 0x177:player + 0x182] == bytes.fromhex('48 8D 4D 08 44 88 A6 91 00 00 00'), build
    assert bytes.fromhex('48 8B 45 40 83 3C D8 00 4C 8D 3C D8 48 8B 7D 28') in img[player:player + 448], build
    assert img[player + 0x149] == 0xe8 and call(player + 0x149) == builder, build
    # Message type 0 (player) and the clear bit at buffer+0x79 = player+0x91.
    # Even zero keys produce one clear chunk. Nonempty chunks carry that bit too.
    assert bytes.fromhex('48 8D 4E 18 C6 41 7C 00 C6 46 12 00') in img[player:player + 0x149], build
    assert bytes.fromhex('80 79 79 00 75 0B 80 79 7B 00 75 05 45 32 ED EB 03 41 B5 01') in img[builder:builder + 64], build
    assert bytes.fromhex('C6 40 12 01 44 89 60 04 89 68 08 C7 40 0C 01 00 00 00') in img[builder:builder + 240], build
    assert bytes.fromhex('44 88 6F 12 44 89 7F 08 44 89 77 0C') in img[builder:builder + 448], build


HAS_ENTITY_BUILDS = {27235125, 27410843}


def wire_upload_results():
    """Return {sha256: 'HasEntity'|'IsNew'} parsed from native/services/characters/server_wire.h."""
    src = (ROOT / 'native/services/characters/server_wire.h').read_text(encoding='utf-8')
    m = re.search(r'constexpr\s+UploadResult\s+upload_result\s*\(\s*std::string_view\s+sha\s*\)\s*\{(?P<body>.*?)\n\}', src, re.S)
    assert m, 'upload_result not found in server_wire.h'
    body = re.sub(r'/\*.*?\*/', '', m.group('body'), flags=re.S)
    body = re.sub(r'//[^\n]*', '', body)
    tail = re.search(r'return\s+UploadResult::Unknown\s*;\s*$', body)
    assert tail, 'upload_result must default to UploadResult::Unknown'
    head = body[:tail.start()]
    branch_re = re.compile(r'if\s*\((?P<cond>[^)]+)\)\s*return\s+UploadResult::(?P<kind>HasEntity|IsNew)\s*;', re.S)
    classified = {}
    pos = 0
    for branch in branch_re.finditer(head):
        assert not head[pos:branch.start()].strip(), f'unexpected statement in upload_result: {head[pos:branch.start()].strip()!r}'
        pos = branch.end()
        parts = [p.strip() for p in branch.group('cond').split('||')]
        assert parts and all(re.fullmatch(r'sha\s*==\s*"([0-9a-f]{64})"', p) for p in parts), branch.group(0)
        for part in parts:
            sha = re.search(r'"([0-9a-f]{64})"', part).group(1)
            assert sha not in classified, f'duplicate sha in upload_result: {sha}'
            classified[sha] = branch.group('kind')
    assert not head[pos:].strip(), f'unexpected statement in upload_result: {head[pos:].strip()!r}'
    return classified


def verify(build, path, qualification, doc, wire_formats):
    assert hashlib.sha256(path.read_bytes()).hexdigest() == qualification['exe_sha256'], path
    expected_kind = 'HasEntity' if build in HAS_ENTITY_BUILDS else 'IsNew'
    assert wire_formats.get(qualification['exe_sha256']) == expected_kind, (
        build, qualification['exe_sha256'], wire_formats.get(qualification['exe_sha256']), expected_kind)
    image = Image(path)
    syms, consts, features = Resolver(image, doc).run()
    gate = doc['features'][FEATURE]
    missing = [n for n in gate['symbols'] if not syms.get(n, {}).get('ok')]
    assert not missing, (build, missing)
    assert KNOWLEDGE_FIELDS.items() <= qualification['constants'].items(), build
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
    verify_knowledge(build, img, syms, call)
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
    if build in HAS_ENTITY_BUILDS:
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
    print(f'PASS server {build} — transport, channel 10 full and empty maps, final ack and both reply writers', flush=True)


def main():
    defs = ROOT / 'sigdb/symbols'
    assert FEATURE not in Tree(defs / 'client.json').doc['features']
    doc = Tree(defs / 'server.json').doc
    gate = doc['features'][FEATURE]
    assert all(PREFIX + name in gate['symbols'] for name in NAMES)
    assert set(FIELDS | KNOWLEDGE_FIELDS).issubset(gate['constants'])
    assert {PREFIX + 'PlanKnowledge', PREFIX + 'PlanPlayerKnowledge', '@characters/KnowledgeFlags'} <= set(gate['symbols'])
    for name in ('VerifiedUpload', 'FinalRequest', 'MarkFinal', 'FinalAck', 'ReplyFields'):
        assert '@characters/' + name in gate['symbols']
    builds = gate['qualification']['builds']
    assert {b['steam_build'] for b in builds} == set(EXPECTED)
    wire_formats = wire_upload_results()
    expected_wire = {
        b['exe_sha256']: ('HasEntity' if b['steam_build'] in HAS_ENTITY_BUILDS else 'IsNew')
        for b in builds
    }
    assert wire_formats == expected_wire, ('server_wire.h upload_result mismatch', wire_formats, expected_wire)
    cache = Path(os.environ.get('KILN_GAME_EXES_CACHE', Path.home() / '.local/state/kiln/exe-cache'))
    for entry in builds:
        build = entry['steam_build']
        path = cache / (entry['exe_sha256'] + '.exe')
        if not path.is_file():
            path = Path('/mnt/Dongus/kiln-wave/sfi/out/binaries') / f'server-{build}' / 'enshrouded_server.exe'
        if not path.is_file() and '--require-all' not in sys.argv:
            print(f'SKIP server {build}, archived executable absent')
            continue
        verify(build, path, entry, doc, wire_formats)


if __name__ == '__main__':
    main()
