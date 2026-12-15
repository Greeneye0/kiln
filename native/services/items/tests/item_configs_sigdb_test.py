#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Verify the four item-config/buff hook sites, lookup target, struct constants, and site contracts
on all archived dedicated server and hosted client builds (including Hotfix 9)."""
import hashlib
import os
from pathlib import Path
import json
import sys

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / 'tools/sigport'))
from defs import Tree
from peimg import Image
from sigdb_check import Resolver, check_sites

FEATURE = 'items.gear.configs'
PREFIX = 'items/'
NAMES = ('ApplyItemConfigs', 'ImpactInstanceLookup', 'EquipImpactSlot', 'ApplyBuffDuration', 'ApplyBuffSpawn')
ARMED = ('ApplyItemConfigs', 'EquipImpactSlot', 'ApplyBuffDuration', 'ApplyBuffSpawn')

SERVERS = {
    26404334: ('c5c9fe50c6398d2adedd98923c2d04bf9d9b4af64c1447ac167cdf8f874ff84f', 1528, [0x191ece, 0x9932f0, 0x145a9f, 0x15e2bf, 0x15f691]),
    26430253: ('f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2', 1528, [0x191ece, 0x9932e0, 0x145a9f, 0x15e2bf, 0x15f691]),
    27054986: ('d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605', 1532, [0x1950de, 0x9a4c40, 0x14837f, 0x16102f, 0x162401]),
    27094742: ('3eda8e4e573afc5cea38620d1cc00edfc9944ccab1dc2a9fe8360dfe7c3ed956', 1532, [0x1950de, 0x9a51d0, 0x14837f, 0x16102f, 0x162401]),
    27235125: ('41bef0566eefafc2c40e44d40d3c95249c718958f11a4677980a063e9fa35ea3', 1532, [0x1950ce, 0x9a5060, 0x14836f, 0x16101f, 0x1623f1]),
    27410843: ('8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427', 1532, [0x19511e, 0x9a5240, 0x1483bf, 0x16106f, 0x162441]),
}

CLIENTS = {
    26404966: ('ce6fdba63e27744943b695921383a29133285d359e07671f6ca33a47e2147618', 1528, [0x3f0b4e, 0x123c330, 0x3866af, 0x3b35fd, 0x3b4981]),
    26430625: ('5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77', 1528, [0x3f0c2e, 0x123c400, 0x38678f, 0x3b36dd, 0x3b4a61]),
    27054636: ('9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c', 1532, [0x3f5d9e, 0x126b530, 0x38af0f, 0x3b82dd, 0x3b9661]),
    27063612: ('20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d', 1532, [0x3f5d9e, 0x126c010, 0x38af0f, 0x3b82dd, 0x3b9661]),
    27093864: ('12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33', 1532, [0x3f5ece, 0x126b590, 0x38b03f, 0x3b840d, 0x3b9791]),
    27234833: ('598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6', 1532, [0x3f602e, 0x126bac0, 0x38b12f, 0x3b856d, 0x3b98f1]),
    27410447: ('189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478', 1532, [0x3f602e, 0x126bd10, 0x38b12f, 0x3b856d, 0x3b98f1]),
}

SHARED_FIELDS = {
    'items/CfgEntry.ammoInfo': 0x40,
    'items/CfgProgram.vars': 0x28,
    'items/CfgInit.impact': 0x70,
    'items/CfgInit.system': 0xe0,
    'items/CfgImpact.id': 0x14,
    'items/CfgEntry.pide': 0x0c,
    'items/CfgSlot.pide': 0x0c,
    'items/CfgSlot.impact': 0x14,
    'items/CfgInst.flags': 0x1f2,
    'items/CfgInst.owner': 0x08,
    'items/CfgInst.data': 0x18,
    'items/CfgInst.dataSize': 0x20,
    'items/CfgInst.scaledCount': 0x1e8,
    'items/CfgInst.scaledId': 0x174,
    'items/CfgInst.scaledBase': 0x168,
    'items/BuffCtx.item': 0x10,
    'items/BuffCtx.itemReg': 0xc8,
    'items/PerkSlots.item': 0x08,
    'items/PerkSlots.registry': 0x78,
}


def verify(side, build, path, sha, impact_values_off, rvas, doc):
    assert hashlib.sha256(path.read_bytes()).hexdigest() == sha, path
    image = Image(path)
    resolver = Resolver(image, doc)
    syms, consts, features = resolver.run()
    gate = doc['features'][FEATURE]
    missing = [n for n in gate['symbols'] if not syms.get(n, {}).get('ok')]
    assert not missing, (side, build, missing)
    expected_consts = dict(SHARED_FIELDS)
    expected_consts['items/CfgInfo.impactValues'] = impact_values_off
    if side == 'client':
        expected_consts['items/BuffDur.stack'] = 0x58
    for key, value in expected_consts.items():
        assert consts[key]['ok'] and consts[key]['value'] == value, (side, build, key, consts.get(key))
    assert features[FEATURE], (side, build, FEATURE, features[FEATURE])
    for name, expected in zip(NAMES, rvas):
        assert syms[PREFIX + name]['rva'] == expected, (side, build, name, hex(syms[PREFIX + name]['rva']), hex(expected))
    armed = [PREFIX + n for n in (*ARMED, 'PerkEquip', 'PerkArmor', 'PerkDamage')]
    assert features['items.gear.perks']
    if side == 'client':
        assert features['ui.tooltip.stats'] and features['ui.tooltip.perks']
        stats = {'hasStats': 8, 'primaryType': 9, 'primaryId': 16, 'primaryVal': 20,
                 'secondaryId': 24, 'hasSecondary': 32, 'statRows': 40, 'statCount': 48, 'statCap': 56,
                 'statInline': 80, 'buffRows': 720, 'buffCount': 728, 'buffCap': 736, 'buffInline': 760,
                 'hasBuff': 1400, 'appliedBuff': 2008, 'buffDuration': 2016}
        for field, val in stats.items():
            c = consts['ui/statsModel.' + field]
            assert c['ok'] and c['value'] == val, (build, field, c)
        q = doc['features']['ui.tooltip.stats']['qualification']['builds']
        assert any(row['steam_build'] == build and row['exe_sha256'] == sha for row in q)
        armed += ['ui/DetailStatsModel', 'ui/DetailPerkRows', 'ui/DetailPerkShares']
    armed_doc = {'symbols': {n: doc['symbols'][n] for n in armed}}
    if side == 'client':
        ui_sites = json.loads((ROOT / 'sigdb/symbols/client.d/sites-ui-client.json').read_text())['sites']
        armed_doc['sites'] = {n: ui_sites[n] for n in armed if n in ui_sites}
    sites, bad = check_sites(armed_doc, resolver, syms, consts, path, os.environ.get('KILN_FPTOOL'))
    assert len(sites) == len(armed) and not bad, (side, build, sites)

    # Extra structural invariants on the binary bytes around each hook site
    img = image.img
    apply_rva, lookup_rva, equip_rva, dur_rva, spawn_rva = rvas
    assert img[apply_rva:apply_rva + 4] == bytes.fromhex('41 8B 45 0C')  # mov eax, [r13+0xc]
    assert img[lookup_rva:lookup_rva + 10] == bytes.fromhex('4C 8B C9 85 D2 75 03 33 C0 C3')
    assert img[equip_rva:equip_rva + 5] == bytes.fromhex('39 46 0C 75 26')  # cmp [rsi+0xc], eax; jne
    assert img[dur_rva:dur_rva + 5] == bytes.fromhex('49 8B 54 24 38')  # mov rdx, [r12+0x38]
    assert img[spawn_rva:spawn_rva + 4] == bytes.fromhex('85 DB 0F 84')  # test ebx, ebx; je
    print(f'PASS {side} {build} — apply, lookup, equip-restart, buff-duration and buff-spawn', flush=True)


def main():
    defs = ROOT / 'sigdb/symbols'
    server_doc = Tree(defs / 'server.json').doc
    client_doc = Tree(defs / 'client.json').doc
    for side, doc, table in (('server', server_doc, SERVERS), ('client', client_doc, CLIENTS)):
        gate = doc['features'][FEATURE]
        assert all(PREFIX + name in gate['symbols'] for name in NAMES)
        qbuilds = {b['steam_build']: b for b in gate['qualification']['builds']}
        assert set(qbuilds) == set(table), (side, set(qbuilds), set(table))
        for b, (sha, off, _rvas) in table.items():
            assert qbuilds[b]['exe_sha256'] == sha
            assert qbuilds[b]['constants']['items/CfgInfo.impactValues'] == off

    cache = Path(os.environ.get('KILN_GAME_EXES_CACHE', Path.home() / '.local/state/kiln/exe-cache'))
    for side, doc, table in (('client', client_doc, CLIENTS), ('server', server_doc, SERVERS)):
        if side == 'server' and '--client' in sys.argv:
            continue
        exe_name = 'enshrouded_server.exe' if side == 'server' else 'enshrouded.exe'
        for build, (sha, off, rvas) in table.items():
            path = cache / (sha + '.exe')
            if not path.is_file():
                path = Path('/mnt/Dongus/kiln-wave/sfi/out/binaries') / f'{side}-{build}' / exe_name
            if not path.is_file() and '--require-all' not in sys.argv:
                print(f'SKIP {side} {build}, archived executable absent')
                continue
            verify(side, build, path, sha, off, rvas, doc)


if __name__ == '__main__':
    main()
