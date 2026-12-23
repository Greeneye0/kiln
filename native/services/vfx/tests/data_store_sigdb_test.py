#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The effect data store's signatures (data_store_hook.cpp, game.cpp) on every client build. Read-only static copies of the
executables, never run.

On every copy given it checks:

- the features vfx.data_store and vfx.data_use resolve, at the build's addresses;
- the site that makes the store calls vfx/GpuBufferCreate and vfx/OffsetAllocatorInit, and vfx/DataStoreBufferReturn and
  vfx/DataStoreAllocatorReturn are the return addresses of those two calls (both functions have other callers, so Kiln answers
  for these two only);
- the two patterns that name the allocator's place in the system (vfx/sys.data_store) say the same;
- the allocator (allocate, free, init) is, instruction for instruction, the one that was read for it (docs/re/vfx.md 11): so
  Kiln may make it bigger. Another shape on a new build is no failure of the game's: read it again, then add its hash.

Usage: data_store_sigdb_test.py [--exe <enshrouded.exe> ...] (or KILN_CLIENT_EXE / KILN_CLIENT_NEW_EXE, and the stored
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
from sigdb_check import Resolver, parse  # noqa: E402

import capstone  # noqa: E402

FEATURES = ('vfx.data_store', 'vfx.data_use')
STORED = ('/mnt/Dongus/kiln-wave/sfi/out/binaries', str(Path.home() / 'kiln-runner/game-exes/sfi-binaries'))

# sha256 -> build, GpuBufferCreate, its return, OffsetAllocatorInit, its return, @vfx/Activate.data_block
BUILDS = {
    '5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77': (26430625, 0xfd34c0, 0x19969b, 0x8be1d0, 0x1996e2, 0x1b0010),
    '9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c': (27054636, 0xff6000, 0x19ba4b, 0x8c45d0, 0x19ba92, 0x1b22f0),
    '20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d': (27063612, 0xff6ae0, 0x19ba4b, 0x8c4540, 0x19ba92, 0x1b22f0),
    '12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33': (27093864, 0xff7370, 0x19b95b, 0x8c4640, 0x19b9a2, 0x1b2200),
    '598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6': (27234833, 0xff76a0, 0x19b9ab, 0x8c4a30, 0x19b9f2, 0x1b2250),
    '189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478': (27410447, 0xff7770, 0x19b9ab, 0x8c4ac0, 0x19b9f2, 0x1b2250),
}
# The allocator, from its init: name, offset, length, instructions, hash (call targets and rip displacements left out).
ALLOCATOR = (('allocate', -0x1560, 0x400, 187, '4f6edf2e2676'), ('free outer', 0x1bc0, 0x60, 16, '4a229d6848a8'),
             ('free inner', 0x1c30, 0x400, 96, 'b57e8de08e66'), ('init', 0, 0x120, 66, 'b12cee247dd0'))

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


def shape(image, at, size):
    """The instructions of [at, at + size) up to the first int3, branches as offsets from `at`, calls and rip operands left out."""
    out = []
    for i in MD.disasm(bytes(image.img[at:at + size]), at):
        ops = i.op_str
        if i.mnemonic in ('call', 'jmp') and ops.startswith('0x') or 'rip' in ops:
            ops = '*'
        elif i.mnemonic.startswith('j') and ops.startswith('0x'):
            ops = hex(int(ops, 16) - at)
        out.append(i.mnemonic + ' ' + ops)
        if i.mnemonic == 'int3':
            break
    return len(out), hashlib.sha256('\n'.join(out).encode()).hexdigest()[:12]


def match(image, doc, syms, name):
    """Where the one pattern of a probe (@...) matches, inside its scope if it has one; None unless exactly once."""
    find = doc['symbols'][name]['find'][0]
    lo, hi = 0, len(image.text)
    if 'scope' in find:
        lo = syms[find['scope']['symbol']]['rva'] - image.text_va
        hi = min(hi, lo + find['scope']['size'])
    hits = [m.start() for m in parse(find['pattern'])[0].finditer(image.text, lo, hi)]
    return image.text_va + hits[0] if len(hits) == 1 else None


def called(image, ret):
    """The target of the call that returns to `ret`, or None."""
    if image.img[ret - 5] != 0xe8:
        return None
    return ret + struct.unpack_from('<i', image.img, ret - 4)[0]


def hole(image, doc, symbol, name, at):
    """The value the pattern of `symbol`, matched at `at`, gives the hole `name` (a d32)."""
    pattern = doc['symbols'][symbol]['find'][0]['pattern']
    offset = next(off for n, _, off in parse(pattern)[1] if n == name)
    return struct.unpack_from('<i', image.img, at + offset)[0]


def one(path, doc, seen):
    data = Path(path).read_bytes()
    sha = hashlib.sha256(data).hexdigest()
    if sha not in BUILDS:
        print(f'note: {path}: not one of the client builds in this test; skipped')
        return None
    if BUILDS[sha][0] in seen:  # a second stored copy of the same build
        return None
    build, create, create_ret, init, init_ret, activate = BUILDS[sha]
    image = Image(path)
    syms, consts, feats = Resolver(image, doc).run()
    for f in FEATURES:
        check(feats.get(f) is True, f'{build}: feature {f} resolves')
    want = {'vfx/GpuBufferCreate': create, 'vfx/DataStoreBufferReturn': create_ret, 'vfx/OffsetAllocatorInit': init,
            'vfx/DataStoreAllocatorReturn': init_ret}
    for name, rva in want.items():
        check(syms[name]['rva'] == rva, f'{build}: {name} is {rva:#x}')
    check(match(image, doc, syms, '@vfx/Activate.data_block') == activate, f'{build}: @vfx/Activate.data_block matches once, at {activate:#x}')
    values = {'vfx/sys.data_store': 0x1c60, 'vfx/sys.idle_count': 0x2130}
    for name, v in values.items():
        check(consts[name]['ok'] and consts[name]['value'] == v, f'{build}: {name} is {v:#x}')
    check(called(image, create_ret) == create and called(image, init_ret) == init,
          f'{build}: the site calls the buffer create and returns to {create_ret:#x}, the allocator init and returns to {init_ret:#x}')
    site = match(image, doc, syms, '@vfx/CreateSystem.data_store')
    check(site is not None and site + 72 == create_ret and site + 143 == init_ret, f'{build}: both returns are in the site at {site:#x}')
    check(hole(image, doc, '@vfx/CreateSystem.data_store', 'vfx/sys.data_store', site) ==
          hole(image, doc, '@vfx/Activate.data_block', 'vfx/sys.data_store', activate) == 0x1c60,
          f'{build}: making the store and taking a block name the same allocator, sys+0x1c60')
    for name, offset, size, count, want_hash in ALLOCATOR:
        got = shape(image, init + offset, size)
        check(got == (count, want_hash), f'{build}: the allocator\'s {name} is the code that was read')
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
        print('data_store_sigdb_test: no client executable here; nothing checked')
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
    print(f'data_store_sigdb_test: {checks} checks on {len(seen)} client builds, all passed')
    return 0


if __name__ == '__main__':
    sys.exit(main())
