#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The ground under a shaped body's feet (visuals.body_feet) on every client build: sigdb resolves the two functions that
bring it into the character's space, and they are what Kiln's links were written for (docs/re/character-editor-body.md 3.10).

For each client exe at hand (the exe-cache, then the sfi binaries; a missing one is skipped unless --require-all):
  - both functions and the steps they end with are where expected, each called from one place only;
  - the captured offsets hold what the reverse engineering read;
  - both read the ray results and never write them;
  - the client's program asks for kind 1 and the server world's for 0 or 3;
  - a flipped byte in either solver's call turns the feature off.
"""
import copy
import os
from pathlib import Path
import re
import struct
import sys

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path[:0] = [str(ROOT / 'tools/sigport'), str(Path(__file__).resolve().parent)]
from body_physics_sigdb_test import BIN  # noqa: E402  # the archived programs
from capstone import CS_ARCH_X86, CS_MODE_64, Cs  # noqa: E402
from peimg import Image  # noqa: E402
from sides import merged  # noqa: E402
from sigdb_check import Resolver, parse  # noqa: E402

FEATURE = 'visuals.body_feet'
NAMES = ('anim/FeetPlanes', 'anim/FeetSides', 'anim/PawPlanes', 'anim/PawFeet')
# build: (exe sha256, the four functions)
CLIENTS = {
    26404966: ('ce6fdba63e27744943b695921383a29133285d359e07671f6ca33a47e2147618', (0x9153b0, 0x915830, 0x9155f0, 0x915d00)),
    26430625: ('5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77', (0x915490, 0x915910, 0x9156d0, 0x915de0)),
    27054636: ('9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c', (0x91bac0, 0x91bf40, 0x91bd00, 0x91c410)),
    27063612: ('20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d', (0x91ba30, 0x91beb0, 0x91bc70, 0x91c380)),
    27093864: ('12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33', (0x91bb30, 0x91bfb0, 0x91bd70, 0x91c480)),
    27234833: ('598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6', (0x91bf20, 0x91c3a0, 0x91c160, 0x91c870)),
    27410447: ('189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478', (0x91bff0, 0x91c470, 0x91c230, 0x91c940)),
}
CONSTANTS = {
    'anim/instance.kind': 0xfc4, 'anim/instance.entity': 0xfb0, 'anim/instance.client_kind': 1,
    'anim/feet.ground': 0x68, 'anim/feet.left': 0x90, 'anim/feet.right': 0xb8, 'anim/paws.ground': 0x68,
    'anim/paws.list': 0x98, 'anim/paws.stride': 0x1c, 'anim/paws.normal': 0xc, 'anim/paws.count': 0xc,
}
# neg al; sbb cl, cl; and cl, 3; mov [the request's kind], cl
SERVER_KIND = re.compile(rb'\xf6\xd8\x1a\xc9\x80\xe1\x03\x88\x4d', re.S)
# the register that holds the ray results once the function has them, and the bytes of each function
GROUND = {'anim/FeetPlanes': ('rdi', 0x23e), 'anim/FeetSides': ('rbx', 0x4c9), 'anim/PawPlanes': ('rdi', 0x23e), 'anim/PawFeet': ('r14', 0x37e)}


def subdoc(doc):
    f = doc['features'][FEATURE]
    return {'symbols': {n: doc['symbols'][n] for n in f['symbols'] if n in doc['symbols']},
            'constants': {n: doc['constants'].get(n, {}) for n in f['constants']}, 'features': {FEATURE: f}}


def flipped(image, rva):
    raw = bytearray(image.img)
    raw[rva] ^= 0xff
    out = copy.copy(image)
    out.img = bytes(raw)
    at, size = out.sections['.text']
    out.text = out.img[at:at + size]
    return out


def verify(build, path, doc):
    want = CLIENTS[build][1]
    image = Image(path)
    syms, consts, features = Resolver(image, doc).run()
    assert features[FEATURE], (build, {n: s.get('error') for n, s in syms.items() if not s.get('ok')})
    at = tuple(syms[n]['rva'] for n in NAMES)
    assert at == want, (build, [hex(a) for a in at])
    got = {n: consts[n]['value'] for n in CONSTANTS}
    assert got == CONSTANTS, (build, got)
    img = bytes(image.img)
    lo, size = image.sections['.text']
    text = img[lo:lo + size]
    cs = Cs(CS_ARCH_X86, CS_MODE_64)
    for name, a in zip(NAMES, at):
        assert img[a - 1] == 0xcc, (build, name, 'not a function start')
        calls = [m.start() for m in re.finditer(rb'(?=[\xe8\xe9](....))', text, re.S)
                 if lo + m.start() + 5 + struct.unpack('<i', m.group(1))[0] == a]
        assert len(calls) == 1 and text[calls[0]] == 0xe8, (build, name, 'called from', len(calls), 'places')
        assert struct.pack('<Q', image.base + a) not in img, (build, name, 'a data reference')
        register, length = GROUND[name]
        code = list(cs.disasm(img[a:a + length], a))
        assert code[-1].mnemonic == 'ret' and code[-1].address + 1 == a + length, (build, name, 'its end moved')
        moved = next(i for i, ins in enumerate(code) if ins.mnemonic == 'mov' and ins.op_str == f'{register}, r9')
        for ins in code[moved:]:  # until the epilogue takes the register back
            if ins.mnemonic.startswith('mov') and ins.op_str.startswith(register + ', '):
                break
            to = ins.op_str.split(',')[0]
            assert not ('[' in to and register in to and not ins.mnemonic.startswith(('cmp', 'comiss'))), (build, name, str(ins))
    assert len(SERVER_KIND.findall(text)) == 1, (build, 'the server program asks for another kind')
    resolver = Resolver(image, doc)
    for probe in ('@anim/FeetSolver.planes', '@anim/PawSolver.planes', '@anim/InstanceBind.who'):
        rx, _, _ = parse(doc['symbols'][probe]['find'][0]['pattern'])
        hit, = resolver.scan(rx, resolver.text_lo, resolver.text_hi)
        assert not Resolver(flipped(image, hit), doc).run()[2].get(FEATURE), (build, probe, 'a flipped byte left the feature on')
    print(f'PASS client {build}: {", ".join(f"{n} {a:#x}" for n, a in zip(NAMES, at))}', flush=True)


def main():
    doc = subdoc(merged(ROOT / 'sigdb/symbols/client.json'))
    cache = Path(os.environ.get('KILN_GAME_EXES_CACHE', Path.home() / '.local/state/kiln/exe-cache'))
    seen = 0
    for build, (sha, _) in CLIENTS.items():
        path = cache / (sha + '.exe')
        if not path.is_file():
            path = BIN / f'client-{build}' / 'enshrouded.exe'
        if not path.is_file():
            if '--require-all' in sys.argv:
                raise SystemExit(f'FAIL client {build}: executable absent')
            print(f'SKIP client {build}, archived executable absent')
            continue
        verify(build, path, doc)
        seen += 1
    print(f'body_feet_sigdb_test: {seen} client build(s) checked')


if __name__ == '__main__':
    main()
