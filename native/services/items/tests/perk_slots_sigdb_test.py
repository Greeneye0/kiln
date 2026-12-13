#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Verify the three game consumers and the armed hook contracts on the hosted and dedicated builds."""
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
from sigdb_check import Resolver, check_sites

FEATURE = 'items.gear.perks'
PREFIX = 'items/'
NAMES = ('PerkArmor', 'PerkDamage', 'PerkEquip', 'PerkRegistryFind')
EXPECTED = {
    26404334: [0x142a46, 0x192359, 0x1455ce, 0x93f8f0],
    26430253: [0x142a46, 0x192359, 0x1455ce, 0x93f8e0],
    27054986: [0x145336, 0x195569, 0x147eae, 0x950c00],
    27094742: [0x145336, 0x195569, 0x147eae, 0x951190],
    27235125: [0x145326, 0x195559, 0x147e9e, 0x951020],
}
FIELDS = {'items/PerkSlots.item': 8, 'items/PerkSlots.pide': 12, 'items/ArmorSlot.pide': 0x6c,
          'items/PerkSlots.registry': 0x78}


def verify(build, path, qualification, doc):
    assert hashlib.sha256(path.read_bytes()).hexdigest() == qualification['exe_sha256'], path
    image = Image(path)
    resolver = Resolver(image, doc)
    syms, consts, features = resolver.run()
    gate = doc['features'][FEATURE]
    missing = [n for n in gate['symbols'] if not syms.get(n, {}).get('ok')]
    assert not missing, (build, missing)
    for key, value in (FIELDS | qualification['constants']).items():
        assert consts[key]['ok'] and consts[key]['value'] == value, (build, key, consts[key])
    assert consts['items/PerkSlots.ids']['value'] == 24 + consts['items/PerkSlots.delta']['value']
    assert features[FEATURE], (build, FEATURE, features[FEATURE])
    for name, expected in zip(NAMES, EXPECTED[build]):
        assert syms[PREFIX + name]['rva'] == expected, (build, name, hex(syms[PREFIX + name]['rva']))
    armed = {'symbols': {PREFIX + n: doc['symbols'][PREFIX + n] for n in NAMES[:3]}}
    sites, bad = check_sites(armed, resolver, syms, consts, path, os.environ.get('KILN_FPTOOL'))
    assert len(sites) == 3 and not bad, (build, sites)

    img = image.img
    armor, damage, equip, find = EXPECTED[build]
    def call(pos):
        assert img[pos] == 0xe8
        return pos + 5 + struct.unpack_from('<i', img, pos + 1)[0]

    assert call(armor) == call(damage) == call(equip + 78) == find
    # This is the only lookup that reads armor's ItemInfo IDs, once for each unlocked perk.
    assert bytes.fromhex('48 FF C3 48 83 C7 04 48 3B DD 72 C4') in img[armor:armor + 65]
    assert img[damage - 157:damage - 151] == bytes.fromhex('8B 59 0C 49 8B 09')
    assert bytes.fromhex('41 0F B6 46 01 48 FF C3 48 83 C7 04 48 3B D8') in img[damage:damage + 164]
    # Enter with the item's +0xc entity and save the selected ID in the impact. Locking a slot
    # checks and destroys its previous impact. Subsequent slots reload unlocked independently.
    caller = img.find(bytes.fromhex('45 8B 47 0C 49 8B 96 B0 00 00 00 49 8B 0E'), equip, equip + 4096)
    assert caller > 0 and call(caller + 36) == equip - 94
    assert bytes.fromhex('8B 47 14') in img[equip + 400:equip + 500]
    assert bytes.fromhex('49 FF C6 48 83 C7 04 49 83 FE 05') in img[equip:equip + 900]
    assert bytes.fromhex('85 C9 74 69 83 BA E4 00 00 00 00') in img[find:find + 32]
    print(f'PASS build {build} — equipped impacts, armor, damage and live registry', flush=True)


def main():
    defs = ROOT / 'sigdb/symbols'
    client = Tree(defs / 'client.json').doc
    doc = Tree(defs / 'server.json').doc
    gate = doc['features'][FEATURE]
    assert all(PREFIX + name in gate['symbols'] for name in NAMES)
    assert set(FIELDS).issubset(gate['constants'])
    builds = gate['qualification']['builds']
    assert {b['steam_build'] for b in builds} == set(EXPECTED)
    build = 27234833
    EXPECTED[build] = [0x387e46, 0x3f64b9, 0x38ac5e, 0xeb9540]
    path = Path('/mnt/Dongus/kiln-wave/sfi/out/binaries/client-27234833/enshrouded.exe')
    if path.is_file() or '--require-all' in sys.argv:
        verify(build, path, {'exe_sha256': '598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6',
                             'constants': {'items/PerkSlots.ids': 1628}}, client)
    if '--client' in sys.argv:
        return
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
