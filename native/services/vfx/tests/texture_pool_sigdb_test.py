#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The effect texture pool's signatures (texture_pool_hook.cpp) on every client build. Read-only static copies of the
executables, never run.

On every copy given it checks:

- the features vfx.texture_pool, vfx.texture_memory and vfx.texture_slots resolve, at the build's addresses;
- the loader's constructor has two callers, and vfx/TextureLoaderEffectsReturn is the return address of one of them
  (the effects'; the other loader is not Kiln's to change);
- that caller fills the config's pool, skipped levels and slot count where the constructor reads them (0x20, 0x28, 0x2c);
- a loader whose pool cannot be allocated returns null after cleaning up, so Kiln may make it again with the game's values.

Usage: texture_pool_sigdb_test.py [--exe <enshrouded.exe> ...] (or KILN_CLIENT_EXE / KILN_CLIENT_NEW_EXE, and the stored
copies when they are there). Without any exe it says so and exits 0. Needs python3-capstone."""
import argparse
import glob
import hashlib
import os
from pathlib import Path
import struct
import sys

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / 'tools/sigport'))
from peimg import Image  # noqa: E402
from sides import merged  # noqa: E402
from sigdb_check import Resolver  # noqa: E402

import capstone  # noqa: E402

FEATURES = ('vfx.texture_pool', 'vfx.texture_memory', 'vfx.texture_slots')
STORED = ('/mnt/Dongus/kiln-wave/sfi/out/binaries', str(Path.home() / 'kiln-runner/game-exes/sfi-binaries'))

# sha256 -> build, the constructor, the effects' return address, the graphics settings function, the descriptor range
# allocator's caller and the device's offset to it
BUILDS = {
    '5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77': (26430625, 0x187d90, 0x19887a, 0xfa080, 0xfc6040, 0x8c8),
    '9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c': (27054636, 0x18a140, 0x19ac2a, 0xfb800, 0xfe89f0, 0x8d0),
    '20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d': (27063612, 0x18a140, 0x19ac2a, 0xfb800, 0xfe94d0, 0x8d0),
    '12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33': (27093864, 0x18a050, 0x19ab3a, 0xfb6f0, 0xfe9d60, 0x8d0),
    '598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6': (27234833, 0x18a0a0, 0x19ab8a, 0xfb740, 0xfea090, 0x8d0),
    '189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478': (27410447, 0x18a0a0, 0x19ab8a, 0xfb740, 0xfea160, 0x8d0),
}

MD = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)
checks = 0


def check(ok, text):
    global checks
    checks += 1
    if not ok:
        raise AssertionError(text)
    print('PASS ' + text, flush=True)


def callers(image, target):
    t, va = image.text, image.text_va
    out = []
    i = t.find(b'\xe8')
    while i != -1:
        if i + 5 <= len(t) and va + i + 5 + struct.unpack_from('<i', t, i + 1)[0] == target:
            out.append(va + i)
        i = t.find(b'\xe8', i + 1)
    return out


def config_stores(image, ret):
    """The effects' caller, the 43 bytes before the return address: the pool, skip and slot stores' rbp offsets."""
    ins = list(MD.disasm(bytes(image.img[ret - 43:ret]), ret - 43))
    stores = []
    for i in ins:
        if i.mnemonic == 'mov' and i.op_str.startswith(('qword ptr [rbp', 'dword ptr [rbp')):
            at = i.op_str.split('[rbp ', 1)[1].split(']', 1)[0]
            stores.append(int(at.replace(' ', ''), 16))
    return stores, ins


def one(path, doc, seen):
    data = Path(path).read_bytes()
    sha = hashlib.sha256(data).hexdigest()
    if sha not in BUILDS:
        print(f'note: {path}: not one of the client builds in this test; skipped')
        return None
    if BUILDS[sha][0] in seen:  # a second stored copy of the same build
        return None
    build, ctor, ret, settings, slots_alloc, bindless = BUILDS[sha]
    image = Image(path)
    syms, consts, feats = Resolver(image, doc).run()
    for f in FEATURES:
        check(feats.get(f) is True, f'{build}: feature {f} resolves')
    want = {'vfx/TextureLoaderCreate': ctor, 'vfx/TextureLoaderEffectsReturn': ret, 'vfx/GraphicsTextureSettings': settings,
            'vfx/TextureSlotsAllocate': slots_alloc}
    for name, rva in want.items():
        check(syms[name]['rva'] == rva, f'{build}: {name} is {rva:#x}')
    values = {'vfx/texture_config.pool': 0x20, 'vfx/texture_config.skip': 0x28, 'vfx/texture_config.slots': 0x2c,
              'vfx/device.properties': 0x280, 'vfx/device_properties.memory': 0x188, 'vfx/device.bindless': bindless,
              'vfx/ranges.free_head': 0x50, 'vfx/range_node.next': 0x8, 'vfx/range_node.range': 0x10}
    for name, v in values.items():
        check(consts[name]['ok'] and consts[name]['value'] == v, f'{build}: {name} is {v:#x}')
    called = callers(image, ctor)
    check(len(called) == 2 and ret - 5 in called, f'{build}: the constructor has two callers, the effects\' one returns to {ret:#x}')
    stores, ins = config_stores(image, ret)
    check(len(stores) == 3 and stores[1] == stores[0] + 8 and stores[2] == stores[0] + 0xc,
          f'{build}: the effects\' caller stores the pool, then the skipped levels 8 bytes on, then the slots 0xc on')
    check(ins[-1].mnemonic == 'call', f'{build}: the return address follows a call')
    body = bytes(image.img[ctor:ctor + 0x600])
    at = body.find(bytes.fromhex('48894628 4885c0 75'))
    check(at >= 0 and body.find(b'\x33\xc0\xeb', at, at + 0x48) > at,
          f'{build}: without its pool memory the constructor cleans up and returns null')
    return build


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--exe', action='append', default=[])
    args = ap.parse_args()
    exes = list(args.exe)
    if not exes:
        exes = [os.environ[n] for n in ('KILN_CLIENT_EXE', 'KILN_CLIENT_NEW_EXE') if os.environ.get(n)]
        for root in STORED:
            exes += sorted(glob.glob(root + '/client-*/enshrouded.exe'))
    if not exes:
        print('texture_pool_sigdb_test: no client executable here; nothing checked')
        return 0
    doc = merged(str(ROOT / 'sigdb/symbols/client.json'))
    seen = set()
    for path in exes:
        build = one(path, doc, seen)
        if build:
            seen.add(build)
    missing = sorted(set(b for b, *_ in BUILDS.values()) - seen)
    if missing:
        print(f'note: not checked, no copy here: {", ".join(map(str, missing))}')
    print(f'texture_pool_sigdb_test: {checks} checks on {len(seen)} client builds, all passed')
    return 0


if __name__ == '__main__':
    sys.exit(main())
