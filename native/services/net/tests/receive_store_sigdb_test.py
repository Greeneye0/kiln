#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The store for received messages (receive_store_hook.cpp) on every client build. Read-only static copies of the
executables, never run.

On every copy given it checks:

- the features net.receive_store and net.receive_store_room resolve, and the session's create and init are at the
  build's addresses;
- the session is made by one call, the app's creation step, and at that call the config at r8 holds the game's sizes:
  send 8 MiB at +0x18, receive 1 MiB at +0x20, meta 16 MiB at +0x28 (so the hook's "exactly 1 MiB" is the game's);
- the three heaps the init makes with those fields are named, in that order, SessionMessageSendAllocator,
  SessionMessageReceiveAllocator and SessionMessageMetaAllocator;
- the parent heap the app passes (rdx) is Game_ClientPermanent, 210 MiB: the app keeps that heap in its field +0x580;
- the features are the client's only (a dedicated server's own store is 50 MiB, and Kiln leaves it).

Usage: receive_store_sigdb_test.py [--exe <enshrouded.exe> ...] (or KILN_CLIENT_EXE / KILN_CLIENT_NEW_EXE, and the
stored copies when they are there). Without any exe it says so and exits 0. Needs python3 only."""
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

FEATURES = ('net.receive_store', 'net.receive_store_room')
STORED = ('/mnt/Dongus/kiln-wave/sfi/out/binaries', str(Path.home() / 'kiln-runner/game-exes/sfi-binaries'))
MIB = 1 << 20

# sha256 -> build, the session's create, its init
BUILDS = {
    '5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77': (26430625, 0xa686e0, 0xa68aa0),
    '9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c': (27054636, 0xa6eda0, 0xa6f160),
    '20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d': (27063612, 0xa6ed10, 0xa6f0d0),
    '12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33': (27093864, 0xa6f260, 0xa6f620),
    '598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6': (27234833, 0xa6f4d0, 0xa6f890),
    '189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478': (27410447, 0xa6f5a0, 0xa6f960),
}
HEAPS = (('send', b'SessionMessageSendAllocator', 0x18, 8 * MIB),
         ('receive', b'SessionMessageReceiveAllocator', 0x20, 1 * MIB),
         ('meta', b'SessionMessageMetaAllocator', 0x28, 16 * MIB))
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


def calls_to(image, target):
    t, va = image.text, image.text_va
    out = []
    i = t.find(b'\xe8')
    while i != -1:
        if i + 5 <= len(t) and va + i + 5 + struct.unpack_from('<i', t, i + 1)[0] == target:
            out.append(va + i)
        i = t.find(b'\xe8', i + 1)
    return out


def string_at(image, rva):
    end = bytes(image.img[rva:rva + 64]).find(b'\0')
    return bytes(image.img[rva:rva + end]) if end >= 0 else b''


def lea_targets(image, lo, hi, opcode):
    """(offset, target) of every `lea reg, [rip + disp32]` with this REX and ModRM in [lo, hi)."""
    out = []
    body = bytes(image.img[lo:hi])
    i = body.find(opcode)
    while i != -1 and i + 7 <= len(body):
        out.append((lo + i, lo + i + 7 + struct.unpack_from('<i', body, i + 3)[0]))
        i = body.find(opcode, i + 1)
    return out


def one(path, doc, server_doc, seen):
    data = Path(path).read_bytes()
    sha = hashlib.sha256(data).hexdigest()
    if sha not in BUILDS:
        print(f'note: {path}: not one of the client builds in this test; skipped')
        return None
    if BUILDS[sha][0] in seen:  # a second stored copy of the same build
        return None
    build, create, init = BUILDS[sha]
    image = Image(path)
    syms, consts, feats = Resolver(image, doc).run()
    for f in FEATURES:
        check(feats.get(f) is True, f'{build}: feature {f} resolves')
    for name, rva in (('net/SessionCreate', create), ('net/SessionInit', init)):
        check(syms[name]['rva'] == rva, f'{build}: {name} is {rva:#x}')
    for name, off in (('send', 0x18), ('receive', 0x20), ('meta', 0x28)):
        c = consts[f'net/session_config.{name}']
        check(c['ok'] and c['value'] == off, f'{build}: net/session_config.{name} is {off:#x}')
    check(all(f not in server_doc['features'] for f in FEATURES), f'{build}: the features are not the server\'s')

    # the app's one call, and what it fills the config with: lea r8, [rbp + D]; mov qword ptr [rbp + D + field], size
    called = calls_to(image, create)
    check(len(called) == 1, f'{build}: the session is made by one call ({[hex(c) for c in called]})')
    before = bytes(image.img[called[0] - 0xa0:called[0]])
    lea = before.rfind(b'\x4c\x8d\x85')  # lea r8, [rbp + disp32]
    check(lea >= 0, f'{build}: the call takes its config from the caller\'s frame')
    base = struct.unpack_from('<i', before, lea + 3)[0]
    for name, _, off, size in HEAPS:
        want = b'\x48\xc7\x85' + struct.pack('<iI', base + off, size)  # mov qword ptr [rbp + disp32], imm32
        check(before.count(want) == 1, f'{build}: the config holds {size // MIB} MiB for the {name} heap at +{off:#x}')
    check(b'\x48\x8b\x96\x80\x05\x00\x00' in before, f'{build}: the call takes its parent heap from the app\'s field +0x580')

    # the init's three heaps: the name (lea rax) comes before each create
    names = [(at, string_at(image, to)) for at, to in lea_targets(image, init, init + 0x600, b'\x48\x8d\x05')]
    order = [n for _, n in names if n.startswith(b'SessionMessage')]
    check(order == [h[1] for h in HEAPS], f'{build}: the init makes the send, receive and meta heaps in that order')

    # the parent: the app's creation step makes Game_ClientPermanent (210 MiB) over a span at +0x28 and keeps it at +0x580
    named = [at for at, to in lea_targets(image, image.text_va, image.text_va + len(image.text), b'\x48\x8d\x05')
             if string_at(image, to) == b'Game_ClientPermanent']
    check(len(named) == 1, f'{build}: one place names Game_ClientPermanent')
    body = bytes(image.img[named[0] - 0x80:named[0] + 0x180])
    size = body.find(b'\x41\xb8' + struct.pack('<I', 210 * MIB))  # mov r8d, 210 MiB
    keep = body.find(b'\x48\x8d\x7e\x28')  # lea rdi, [rsi + 0x28]
    store = body.find(b'\x48\x89\xbe\x80\x05\x00\x00')  # mov [rsi + 0x580], rdi
    check(0 <= size < keep < 0x80 + 7 and store > keep,
          f'{build}: it is 210 MiB, at the app\'s +0x28, and the app keeps it at +0x580')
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
        print('receive_store_sigdb_test: no client executable here; nothing checked')
        return 0
    doc = needed(merged(str(ROOT / 'sigdb/symbols/client.json')), FEATURES)
    server_doc = merged(str(ROOT / 'sigdb/symbols/server.json'))
    seen = set()
    for path in exes:
        build = one(path, doc, server_doc, seen)
        if build:
            seen.add(build)
    missing = sorted(set(b for b, *_ in BUILDS.values()) - seen)
    if missing:
        print(f'note: not checked, no copy here: {", ".join(map(str, missing))}')
    print(f'receive_store_sigdb_test: {checks} checks on {len(seen)} client builds, all passed')
    return 0


if __name__ == '__main__':
    sys.exit(main())
