#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The effect texture pool's signatures (texture_pool_hook.cpp) on every client build. Read-only static copies of the
executables, never run.

On every copy given it checks:

- the features vfx.texture_pool and vfx.texture_memory resolve, at the build's addresses;
- the loader's constructor has two callers, and vfx/TextureLoaderEffectsReturn is the return address of one of them
  (the effects'; the other loader is not Kiln's to change);
- that caller fills the config's pool, skipped levels and slot count where the constructor reads them (0x20, 0x28, 0x2c);
- a loader whose pool cannot be allocated is destroyed and returns null, and the constructor and the destructor are,
  instruction for instruction, the ones that were read for it (docs/re/vfx.md 10): so Kiln may make the loader again with the
  game's own pool. Another shape on a new build is no failure of the game's: read both again, then add its hash.

Usage: texture_pool_sigdb_test.py [--exe <enshrouded.exe> ...] (or KILN_CLIENT_EXE / KILN_CLIENT_NEW_EXE, and the stored
copies when they are there). Without any exe it says so and exits 0. Needs python3-capstone."""
import argparse
import glob
import hashlib
import os
from pathlib import Path
import re
import struct
import sys

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / 'tools/sigport'))
from peimg import Image  # noqa: E402
from sides import merged  # noqa: E402
from sigdb_check import Resolver, parse  # noqa: E402

import capstone  # noqa: E402

FEATURES = ('vfx.texture_pool', 'vfx.texture_memory')
STORED = ('/mnt/Dongus/kiln-wave/sfi/out/binaries', str(Path.home() / 'kiln-runner/game-exes/sfi-binaries'))

# sha256 -> build, the constructor, the effects' return address, the graphics settings function, the loader's destructor
BUILDS = {
    '5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77': (26430625, 0x187d90, 0x19887a, 0xfa080, 0x1884a0),
    '9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c': (27054636, 0x18a140, 0x19ac2a, 0xfb800, 0x18a850),
    '20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d': (27063612, 0x18a140, 0x19ac2a, 0xfb800, 0x18a850),
    '12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33': (27093864, 0x18a050, 0x19ab3a, 0xfb6f0, 0x18a760),
    '598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6': (27234833, 0x18a0a0, 0x19ab8a, 0xfb740, 0x18a7b0),
    '189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478': (27410447, 0x18a0a0, 0x19ab8a, 0xfb740, 0x18a7b0),
}
# The code read for a refused pool: its length, and the hash of its instructions with call targets and rip displacements left out.
CREATE_SHAPE = (0x680, '3d85a4f7d6a67e14')
DESTROY_SHAPE = (0x35c, '6ab20fda52dc6077')

MD = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)
checks = 0


def check(ok, text):
    global checks
    checks += 1
    if not ok:
        raise AssertionError(text)
    print('PASS ' + text, flush=True)


def needed(doc, features):
    """The part of `doc` that decides these features: their names, every pattern that captures one of them, and the scopes."""
    names = set()
    for f in features:
        names.update(doc['features'][f].get('symbols', []) + doc['features'][f].get('constants', []))
    symbols = {}
    grown = True
    while grown:
        grown = False
        for name, d in doc['symbols'].items():
            if name in symbols or not (name in names or any(h[0] in names for f in d['find'] for h in parse(f['pattern'])[1])):
                continue
            symbols[name] = d
            names.update(f['scope']['symbol'] for f in d['find'] if 'scope' in f)
            grown = True
    return {'symbols': symbols, 'constants': {n: d for n, d in doc.get('constants', {}).items() if n in names},
            'features': {f: doc['features'][f] for f in features}}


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


def shape(image, at, size):
    """The instructions of [at, at + size), each branch inside it as an offset, every address outside it left out."""
    out = []
    for i in MD.disasm(bytes(image.img[at:at + size]), at):
        ops = i.op_str
        if (i.mnemonic == 'call' or i.mnemonic.startswith('j')) and re.fullmatch(r'0x[0-9a-f]+', ops):
            ops = f'{int(ops, 16) - at:#x}' if at <= int(ops, 16) < at + size else 'outside'
        out.append(i.mnemonic + ' ' + re.sub(r'rip [+-] (?:0x[0-9a-f]+|[0-9]+)', 'rip', ops))
    return hashlib.sha256('\n'.join(out).encode()).hexdigest()[:16]


def one(path, doc, seen):
    data = Path(path).read_bytes()
    sha = hashlib.sha256(data).hexdigest()
    if sha not in BUILDS:
        print(f'note: {path}: not one of the client builds in this test; skipped')
        return None
    if BUILDS[sha][0] in seen:  # a second stored copy of the same build
        return None
    build, ctor, ret, settings, dtor = BUILDS[sha]
    image = Image(path)
    syms, consts, feats = Resolver(image, doc).run()
    for f in FEATURES:
        check(feats.get(f) is True, f'{build}: feature {f} resolves')
    want = {'vfx/TextureLoaderCreate': ctor, 'vfx/TextureLoaderEffectsReturn': ret, 'vfx/GraphicsTextureSettings': settings}
    for name, rva in want.items():
        check(syms[name]['rva'] == rva, f'{build}: {name} is {rva:#x}')
    values = {'vfx/texture_config.pool': 0x20, 'vfx/texture_config.skip': 0x28, 'vfx/texture_config.slots': 0x2c,
              'vfx/device.properties': 0x280, 'vfx/device_properties.memory': 0x188}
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
    end = body.find(b'\x33\xc0\xeb', at, at + 0x48)  # xor eax, eax; jmp to the end
    check(at >= 0 and end > at and body[end - 5] == 0xe8 and ctor + end + struct.unpack_from('<i', body, end - 4)[0] == dtor,
          f'{build}: without its pool memory the constructor destroys the loader ({dtor:#x}) and returns null')
    check(shape(image, ctor, CREATE_SHAPE[0]) == CREATE_SHAPE[1] and shape(image, dtor, DESTROY_SHAPE[0]) == DESTROY_SHAPE[1],
          f'{build}: the constructor and the destructor are the code that was read')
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
    doc = needed(merged(str(ROOT / 'sigdb/symbols/client.json')), FEATURES)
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
