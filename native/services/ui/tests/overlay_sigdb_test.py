#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Static proofs of the whole-character overlay's game sites (feature ui.model_overlay,
sigdb/symbols/client.d/model-overlay.json and what it shares with the character preview and the native images) on
explicit read-only client exes; nothing is run and no file is changed.

    python3 -I native/services/ui/tests/overlay_sigdb_test.py [client.exe ...]

Without arguments it takes KILN_CLIENT_EXE and the measured clients under /mnt/Dongus/kiln-wave/sfi/out/binaries when they
exist; a missing exe is skipped, and with none the test only checks the files' own shape. Only the definitions the feature
needs are resolved (and every definition that captures one of their names, so a disagreeing capture still shows).
Per exe:
  1. ui.model_overlay resolves; each pattern of model-overlay.json matches exactly once inside its scope;
  2. render/AllocateBindlessRange is a function's start (the exception directory);
  3. preview/VulkanCreateTexture turns usage bit 0x02 into TRANSFER_DST and 0x04 into SAMPLED (one site), so usage
     ui/image.usage_sampled (6) makes an image Upload can write and a shader can sample, with no storage bit;
  4. the mip count's place in the description is inside it and apart from the sample count, format and usage bytes;
  5. both formats (overlay_store_core.h) are within the engine-to-Vulkan converter's range, where engine format n is
     VkFormat n (character_preview_sigdb_test.py proves that for every case);
  6. Upload's result block fits the room overlay_store.cpp gives it (native_images_sigdb_test.py proves the recorded
     ui/upload.result_bytes is all Upload writes).
"""
import copy
import json
import os
import re
import struct
import sys
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / 'tools/sigport'))
from peimg import Image  # noqa: E402
from sides import compose  # noqa: E402
from sigdb_check import Resolver, parse  # noqa: E402

BIN = Path('/mnt/Dongus/kiln-wave/sfi/out/binaries')
FEATURE = 'ui.model_overlay'
OWN = ROOT / 'sigdb/symbols/client.d/model-overlay.json'
UI = ROOT / 'native/services/ui'
USAGE_PIN = '8B D1 83 CA 02 41 F6 C0 02 0F 44 D1 8B CA 83 C9 04 41 F6 C0 04 0F 44 CA'
checks = 0


def check(ok, text):
    global checks
    checks += 1
    if not ok:
        raise AssertionError(text)
    print('PASS ' + text, flush=True)


def composed():
    doc = {'symbols': {}, 'constants': {}, 'features': {}}
    for _, part, _ in compose('client'):
        for k in doc:
            doc[k].update(copy.deepcopy(part.get(k, {})))
    return doc


def needed(doc):
    """doc with only the symbols the feature needs: its own, their scopes, and every symbol whose pattern captures one of
    those names"""
    feat = doc['features'][FEATURE]
    want = set(feat['symbols']) | set(feat['constants'])
    picked = {}
    while True:
        before = (len(picked), len(want))
        for name, sym in doc['symbols'].items():
            captured = {hole for f in sym['find'] for hole, _, _ in parse(f['pattern'])[1]}
            if name in want or captured & want:
                picked[name] = sym
                want |= {f['scope']['symbol'] for f in sym['find'] if 'scope' in f}
                want.add(name)
        if (len(picked), len(want)) == before:
            return {'symbols': picked, 'constants': doc['constants'], 'features': {FEATURE: feat}}


def function_starts(path, image):
    raw = Path(path).read_bytes()
    pe = struct.unpack_from('<I', raw, 0x3C)[0]
    rva, size = struct.unpack_from('<II', raw, pe + 24 + 112 + 3 * 8)
    return {struct.unpack_from('<I', image.img, rva + i)[0] for i in range(0, size, 12)}


def matches(image, pattern, lo, hi):
    rx = parse(pattern)[0]
    out, i = [], lo
    while True:
        m = rx.search(image.img, i, hi)
        if not m:
            return out
        out.append(m.start())
        i = m.start() + 1


def source_value(path, pattern, what):
    found = re.search(pattern, path.read_text())
    check(found is not None, f'{path.name} has {what}')
    return [int(g, 0) for g in found.groups()]


def shape(own, doc):
    feat = own['features'][FEATURE]
    for name in feat['symbols']:
        check(name in doc['symbols'], f'{name} is a defined client symbol')
    for name in feat['constants']:
        check(name in doc['constants'], f'{name} is a defined client constant')


def run(exe, own, doc):
    print(f'---- {exe}')
    image = Image(exe)
    img = image.img
    found, consts, feats = Resolver(image, needed(doc)).run()
    if not feats.get(FEATURE):
        missing = [n for n in own['features'][FEATURE]['symbols'] if not found.get(n, {}).get('ok')]
        missing += [n for n in own['features'][FEATURE]['constants'] if consts.get(n, {}).get('value') is None]
        raise AssertionError(f'{exe}: {FEATURE} does not resolve: {missing}')
    check(True, f'{FEATURE} resolves')
    c = {n: consts[n]['value'] for n in own['features'][FEATURE]['constants']}

    # 1. each pattern, once
    for name, sym in own['symbols'].items():
        for f in sym['find']:
            lo, hi = image.text_va, image.text_va + len(image.text)
            if 'scope' in f:
                lo = found[f['scope']['symbol']]['rva']
                hi = lo + f['scope']['size']
            hits = matches(image, f['pattern'], lo, hi)
            check(len(hits) == 1, f'{name}\'s pattern matches exactly once ({len(hits)})')

    # 2. a function, not a place inside one
    at = found['render/AllocateBindlessRange']['rva']
    check(at in function_starts(exe, image), f'render/AllocateBindlessRange ({at:#x}) is a function\'s start')

    # 3. the usage byte
    vct = found['preview/VulkanCreateTexture']['rva']
    size = own['symbols']['@preview/DescriptionMips']['find'][0]['scope']['size']
    pins = matches(image, USAGE_PIN, vct, vct + size)
    check(len(pins) == 1, f'preview/VulkanCreateTexture turns usage bit 0x02 into TRANSFER_DST, 0x04 into SAMPLED ({len(pins)} site)')
    check(c['ui/image.usage_sampled'] == 6, 'ui/image.usage_sampled is transfer dst + sampled')

    # 4. the mip count's byte
    mips, desc_bytes = c['preview/image_desc.mips'], c['preview/image_desc.bytes']
    taken = {0x13, 0x15, 0x16, 0x17}  # samples, format, the usage word
    check(0 <= mips < desc_bytes and mips not in taken, f'the mip count is at +{mips:#x} of the {desc_bytes:#x}-byte description')

    # 5. the formats
    formats = source_value(UI / 'overlay_store_core.h', r'kFormatSrgb = (\d+), kFormatTable = (\d+);', 'the two formats')
    top = doc['constants']['preview/vk_format.max']['value']
    check(all(0 < f <= top for f in formats), f'formats {formats} are within the converter\'s range (0..{top:#x})')

    # 6. Upload's result block
    room = source_value(UI / 'overlay_store.cpp', r'kUploadRoom = (0x[0-9a-fA-F]+|\d+);', 'its room for Upload\'s result')[0]
    check(room >= c['ui/upload.result_bytes'], f'Upload\'s result ({c["ui/upload.result_bytes"]:#x}) fits Kiln\'s {room:#x} bytes')


def main():
    own = json.loads(OWN.read_text())
    doc = composed()
    shape(own, doc)
    exes = sys.argv[1:]
    if not exes:
        env = os.environ.get('KILN_CLIENT_EXE')
        exes = [env] if env else []
        for p in sorted(BIN.glob('client-*/enshrouded.exe')):
            if str(p) not in exes:
                exes.append(str(p))
    for exe in exes:
        run(exe, own, doc)
    note = '' if exes else ' (no client exe here: the shape only)'
    print(f'overlay sigdb: {checks} checks passed{note}')


if __name__ == '__main__':
    main()
