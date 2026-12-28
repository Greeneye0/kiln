#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Read-only checks of what 1.0's pictures of the world and frame costs take from the game client (native/services/ui/
scene_picture.cpp, native_images.cpp, work_time.cpp; docs/re/client-upscale.md). Nothing is executed, no file is changed.

Three fragments of sigdb/symbols/client.d, each with one feature of its own:
  scene-picture.json  render.scene_picture  the FSR 3 branch's DeclareUse of the image its compute pass writes
  view-target.json    render.view_target    the description of the game's own scene depth
  frame-stamps.json   render.work_time      the frame's time stamps: who counts, reads and clears them
What is checked:
  1. each feature lists exactly its fragment's sites and constants (preview/target.usage is the preview's), needs the
     features it builds on, and no other feature reads its names; the server has none of the three;
  2. per measured client exe: all three resolve; the sites are where they were read; FsrOutputUseCall is in PassRecord,
     after the inputs, and calls DeclareUse; the stamps' clearing has one caller; the constants are the measured ones;
     a lost site holds exactly its own feature.

    python3 -I native/services/ui/tests/scene_picture_sigdb_test.py [client.exe ...]
Without arguments it takes KILN_CLIENT_EXE and the measured clients under /mnt/Dongus/kiln-wave/sfi/out/binaries when
they exist (a missing one is skipped; with none, only the shape is checked).
"""
import copy
import hashlib
import json
import os
import struct
import sys
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / 'tools/sigport'))
from peimg import Image  # noqa: E402
from sides import merged  # noqa: E402
from sigdb_check import Resolver  # noqa: E402

BIN = Path('/mnt/Dongus/kiln-wave/sfi/out/binaries')
# fragment: (feature, requires, names it borrows, one site whose loss must hold only this feature)
FRAGMENTS = {
    'scene-picture.json': ('render.scene_picture', ['render.capture_world', 'ui.native_images'], set(),
                           'upscale/client.FsrOutputUseCall'),
    'view-target.json': ('render.view_target', ['ui.native_images'], {'preview/target.usage'}, '@render/SceneDepthDesc'),
    'frame-stamps.json': ('render.work_time', ['render.gpu_frames'], set(), '@render/StampTick'),
}
CONSTANTS = {
    'upscale/client.fsr.output_kind': 1, 'upscale/client.fsr.output_use': 0x20000000,
    'render/scene_image.format_depth': 100, 'render/scene_image.usage': 0x44,
    'render/view_target.depth_format': 126, 'render/view_target.depth_start': 0x0104,
    'render/view_target.depth_start_at': 0x2D, 'render/view_target.depth_usage': 0x14, 'preview/target.usage': 0x4C,
    'render/device.stamp_pool': 0xC38, 'render/frame.stamp_pairs': 0x274, 'render/frame.number': 0x18,
    'render/stamps.pairs': 256, 'render/stamp_pool.handle': 0x18, 'render/backend.device': 0x798, 'render/backend.tick': 0xD10,
}
# build: (exe sha256, {site: rva})
BUILDS = {
    27410447: ('189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478',
               {'render/FrameStampsReset': 0x1031590}),
}
checks = 0


def check(ok, text):
    global checks
    checks += 1
    if not ok:
        raise AssertionError(text)
    print('PASS ' + text, flush=True)


def reads(feature):
    return set(feature.get('symbols', [])) | set(feature.get('constants', []))


def shape():
    client = merged(ROOT / 'sigdb/symbols/client.json')
    server = merged(ROOT / 'sigdb/symbols/server.json')
    for file, (name, requires, borrowed, _) in FRAGMENTS.items():
        doc = json.loads((ROOT / 'sigdb/symbols/client.d' / file).read_text())
        check(doc['side'] == 'client' and list(doc['features']) == [name], f'{file} is a client fragment with one feature')
        feature = doc['features'][name]
        own = set(doc['symbols']) | set(doc['constants'])
        check(reads(feature) == own | borrowed, f'{name} lists exactly its own names')
        check(feature['requires'] == requires, f'{name} requires {requires}')
        others = [n for n, f in client['features'].items() if n != name and own & reads(f)]
        check(not others, f'no other feature reads its names ({others})')
        check(name not in server.get('features', {}), f'the server has no {name}')
    return client


def call_target(image, rva):
    check(image.img[rva] == 0xE8, f'a call at {rva:#x}')
    return rva + 5 + struct.unpack_from('<i', image.img, rva + 1)[0]


def callers(image, target):
    """Every `call rel32` of the code section that reaches `target`."""
    text, base, out, at = image.text, image.text_va, [], -1
    while (at := text.find(b'\xE8', at + 1)) >= 0 and at + 5 <= len(text):
        if base + at + 5 + struct.unpack_from('<i', text, at + 1)[0] == target:
            out.append(base + at)
    return out


def run(exe, client):
    sha = hashlib.sha256(Path(exe).read_bytes()).hexdigest()
    build = next((b for b, row in BUILDS.items() if row[0] == sha), None)
    if build is None:
        print(f'scene picture sigdb: {exe} is not a measured client ({sha[:8]}): skipped')
        return
    print(f'---- client {build} ({sha[:8]})')
    image = Image(exe)
    found, consts, feats = Resolver(image, copy.deepcopy(client)).run()
    for name, *_ in FRAGMENTS.values():
        check(bool(feats.get(name)), f'{build}: {name} resolves')
    for name, value in CONSTANTS.items():
        check(consts[name]['value'] == value, f'{build}: {name} = {value:#x}')
    for name, rva in BUILDS[build][1].items():
        check(found[name]['rva'] == rva, f'{build}: {name} is at {rva:#x}')
    record, site = (found['upscale/client.' + n]['rva'] for n in ('PassRecord', 'FsrOutputUseCall'))
    # the pattern starts before the call; the inputs' uses are declared before it
    call = image.img.index(b'\xE8', image.img.index(b'\x0F\x29\x45\x20', site))
    check(call_target(image, call) == found['upscale/client.DeclareUse']['rva'], f'{build}: the output is declared with DeclareUse')
    check(record < found['upscale/client.FsrDepthUseCall']['rva'] < site < record + 2048, f'{build}: after the inputs, in PassRecord')
    check(callers(image, found['render/FrameStampsReset']['rva']) != [] and
          len(callers(image, found['render/FrameStampsReset']['rva'])) == 1, f'{build}: one caller clears the stamps')
    for name, _, _, lost_site in FRAGMENTS.values():
        lost = copy.deepcopy(client)
        lost['symbols'][lost_site]['find'][0]['pattern'] = 'CC ' * 24 + 'CC'
        _, _, less = Resolver(image, lost).run()
        changed = {n for n in feats if bool(feats[n]) != bool(less.get(n))}
        check(changed == {name}, f'{build}: losing {lost_site} holds exactly {name} ({sorted(changed)})')


def main():
    client = shape()
    exes = sys.argv[1:]
    if not exes:
        env = os.environ.get('KILN_CLIENT_EXE')
        exes = [env] if env else []
        for build in sorted(BUILDS):
            p = BIN / f'client-{build}' / 'enshrouded.exe'
            if p.exists() and str(p) not in exes:
                exes.append(str(p))
    if not exes:
        print(f'scene picture sigdb: {checks} checks passed (no client exe here: the shape only)')
        return
    for exe in exes:
        run(exe, client)
    print(f'scene picture sigdb: {checks} checks passed')


if __name__ == '__main__':
    main()
