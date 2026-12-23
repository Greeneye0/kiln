#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Offline checks of kiln.render's model colours (feature ui.model_colors in sigdb/symbols/client.d/outline.json,
model_colors.cpp); no game process.

On every static client copy there is (KILN_CLIENT_EXE, KILN_CLIENT_NEW_EXE and the wave's copies; read as files, never
run): the feature resolves, the two fields are at 0x20 and 0x2c of the 128-byte instance record, the writes of the tint
and the emissive factor come before the upload call that the tap sits on.
"""
import os
import re
import sys
from pathlib import Path

sys.dont_write_bytecode = True
root = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(root / 'tools/sigport'))
from peimg import Image  # noqa: E402
from sides import compose  # noqa: E402
from sigdb_check import Resolver  # noqa: E402

checks = 0


def check(ok, text):
    global checks
    checks += 1
    if not ok:
        raise AssertionError(text)


doc = {name: d for name, d, _ in compose('client')}['outline.json']
feature = doc['features']['ui.model_colors']
code = (root / 'native/services/ui/model_colors.cpp').read_text()
gated = set(feature['symbols']) | set(feature['constants'])
for name in ('outline/scene.renderer', 'outline/data.sp', 'outline/data.tint_sp', 'outline/data.glow_sp'):
    check(f'"{name}"' in code and name in gated, f'model_colors.cpp reads {name}, gated by the feature')

exes = [Path(p) for p in (os.environ.get('KILN_CLIENT_EXE'), os.environ.get('KILN_CLIENT_NEW_EXE')) if p]
exes += sorted(Path('/mnt/Dongus/kiln-wave/sfi/out/binaries').glob('client-*/enshrouded.exe'))
exes = [p for p in dict.fromkeys(exes) if p.is_file()]
if not exes:
    print(f'model_colors sigdb: {checks} passed; no client exe (set KILN_CLIENT_EXE to a static copy), resolve checks skipped')
    sys.exit(0)

for exe in exes:
    image = Image(exe)
    found, consts, feats = Resolver(image, doc).run()
    check(feats['ui.model_colors'], f'ui.model_colors resolves on {exe.parent.name}')
    data, tint, glow = (consts[n]['value'] for n in ('outline/data.sp', 'outline/data.tint_sp', 'outline/data.glow_sp'))
    check((tint - data, glow - data) == (0x20, 0x2c), f'tint at +0x20 and emissive factor at +0x2c on {exe.parent.name}')
    # A probe is not an address of its own, so the result carries none: ask the image where its pattern sits.
    where = lambda name: image.find(re.sub(r'\{[^}]*:d8\}', '??', doc['symbols'][name]['find'][0]['pattern']))
    tint_at, glow_at = where('@outline/InstanceData.tint'), where('@outline/InstanceData.glow')
    check(len(tint_at) == 1 and len(glow_at) == 1, f'one write of each word on {exe.parent.name}')
    tint_at, glow_at = tint_at[0], glow_at[0]
    call = found['outline/InstanceUpload']['rva']
    check(tint_at < glow_at < call < tint_at + 0x400, f'tint, then emissive, then the upload on {exe.parent.name}')

print(f'model_colors sigdb: {checks} checks PASSED on {len(exes)} client copies')
