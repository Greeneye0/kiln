#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Read-only checks of kiln.render's world captures source (0.2.0-dev.33.x; sigdb feature render.capture_world in
sigdb/symbols/client.d/scene-capture.json; native/services/ui/faces_depth.cpp; docs/kiln/services/
scene-textures-and-surfaces.md). Nothing is executed and no file is changed.

The world capture reads the upscaler pass's colour input, the picture of the world before the game draws its HUD, with
the world-faces depth tap (client.d/world-faces.json). The fragment adds one site: PassRecord's FSR 3 branch loads the
inputs' colour handle to [rsp+0x60] and declares it (DeclareUse) before the depth. What is checked:
  1. the fragment's shape: the feature lists exactly its own site and three constants and requires ui.world_faces.depth;
     its pattern captures only those constants (no vote on a shared symbol); no other feature reads its names; a lost
     site holds exactly render.capture_world (ui.world_faces.depth and upscale.swap keep their state); the server has
     no such feature;
  2. per measured client exe: the composed client set resolves render.capture_world and ui.world_faces.depth; the site
     is where it was measured; its call targets upscale/client.DeclareUse; the colour is declared before the depth
     (upscale/client.FsrDepthUseCall) in the same PassRecord; the colour handle is at +0x10 and its kind and use are the
     depth's (7, 0x8490: SHADER_READ_ONLY_OPTIMAL for a sampled read, as the depth tap declares it).

    python3 -I native/services/ui/tests/scene_capture_sigdb_test.py [client.exe ...]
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
from sigdb_check import HOLE, Resolver  # noqa: E402

BIN = Path('/mnt/Dongus/kiln-wave/sfi/out/binaries')
FRAGMENT = ROOT / 'sigdb/symbols/client.d/scene-capture.json'
FEATURE = 'render.capture_world'
SITE = 'upscale/client.FsrColorUseCall'
CONSTANTS = {'upscale/client.in.color': 0x10, 'upscale/client.fsr.color_kind': 7, 'upscale/client.fsr.color_use': 0x8490}
# build: (exe sha256, the site's rva = the colour's DeclareUse call)
BUILDS = {
    26430625: ('5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77', 0x11AB70),
    27054636: ('9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c', 0x11C4C6),
    27063612: ('20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d', 0x11C4C6),
    27093864: ('12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33', 0x11C3B6),
    27234833: ('598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6', 0x11C406),
}
checks = 0


def check(ok, text):
    global checks
    checks += 1
    if not ok:
        raise AssertionError(text)
    print('PASS ' + text, flush=True)


def captured(doc, name):
    syms, consts = set(), set()
    for f in doc['symbols'][name]['find']:
        for hole, kind in HOLE.findall(f['pattern']):
            (syms if kind == 'rel32' else consts).add(hole)
    return syms, consts


def reads(feature):
    return set(feature.get('symbols', [])) | set(feature.get('constants', []))


def shape():
    doc = json.loads(FRAGMENT.read_text())
    client = merged(ROOT / 'sigdb/symbols/client.json')
    check(doc['side'] == 'client' and 'extends' not in doc, 'the fragment is a standalone client fragment')
    feature = doc['features'][FEATURE]
    check(feature['symbols'] == [SITE] and sorted(feature['constants']) == sorted(CONSTANTS),
          'render.capture_world lists exactly its own site and constants')
    check(feature.get('requires') == ['ui.world_faces.depth'], 'render.capture_world requires ui.world_faces.depth')
    check(sorted(doc['symbols']) == [SITE] and sorted(doc['constants']) == sorted(CONSTANTS),
          'the fragment defines only the site and its constants')
    syms, consts = captured(doc, SITE)
    check(not syms and consts == set(CONSTANTS), 'the site captures its three constants and votes on no shared symbol')
    own = {SITE} | set(CONSTANTS)
    others = [n for n, f in client['features'].items() if n != FEATURE and own & reads(f)]
    check(not others, f'no other feature reads a name of the fragment ({others})')
    held = {n for n, f in client['features'].items() if own & reads(f)}
    check(held == {FEATURE}, 'a lost site holds exactly render.capture_world')
    check('ui.world_faces.depth' in client['features'] and 'upscale.swap' in client['features'],
          'the features it builds on are in the client set')
    server = merged(ROOT / 'sigdb/symbols/server.json')
    check(FEATURE not in server.get('features', {}), 'the server composition has no render.capture_world')
    return client


def call_target(image, rva):
    data = image.img
    check(data[rva] == 0xE8, f'the site at {rva:#x} is a call')
    return rva + 5 + struct.unpack_from('<i', data, rva + 1)[0]


def run(exe, client):
    raw = Path(exe).read_bytes()
    sha = hashlib.sha256(raw).hexdigest()
    build = next((b for b, row in BUILDS.items() if row[0] == sha), None)
    if build is None:
        print(f'scene capture sigdb: {exe} is not a measured client ({sha[:8]}): skipped')
        return
    print(f'---- client {build} ({sha[:8]})')
    image = Image(exe)
    found, consts, feats = Resolver(image, copy.deepcopy(client)).run()
    check(bool(feats.get(FEATURE)) and bool(feats.get('ui.world_faces.depth')),
          f'{build}: render.capture_world and ui.world_faces.depth resolve')
    site = found[SITE]['rva']
    check(site == BUILDS[build][1], f'{build}: the colour\'s DeclareUse call is at {site:#x}')
    check(call_target(image, site) == found['upscale/client.DeclareUse']['rva'], f'{build}: it calls upscale/client.DeclareUse')
    depth_site = found['upscale/client.FsrDepthUseCall']['rva']
    record = found['upscale/client.PassRecord']['rva']
    check(record < site < depth_site < record + 2048, f'{build}: the colour is declared before the depth in PassRecord')
    for name, value in CONSTANTS.items():
        check(consts[name]['value'] == value, f'{build}: {name} = {value:#x}')
    check(consts['upscale/client.fsr.color_kind']['value'] == consts['upscale/client.fsr.input_kind']['value'] and
          consts['upscale/client.fsr.color_use']['value'] == consts['upscale/client.fsr.input_use']['value'],
          f'{build}: the colour is declared with the depth\'s kind and use')
    check(consts['upscale/client.in.color']['value'] + 16 <= consts['upscale/client.in.depth']['value'],
          f'{build}: the colour handle lies before the depth handle')
    # the site lost (a build that moved it): only render.capture_world is held
    lost = copy.deepcopy(client)
    lost['symbols'][SITE]['find'][0]['pattern'] = 'CC ' * 24 + 'CC'
    _, _, lost_feats = Resolver(image, lost).run()
    changed = {n for n in feats if bool(feats[n]) != bool(lost_feats.get(n))}
    check(changed == {FEATURE}, f'{build}: losing the site holds exactly render.capture_world ({sorted(changed)})')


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
        print(f'scene capture sigdb: {checks} checks passed (no client exe here: the shape only)')
        return
    for exe in exes:
        run(exe, client)
    print(f'scene capture sigdb: {checks} checks passed')


if __name__ == '__main__':
    main()
