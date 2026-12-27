#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Offline checks of render.camera's fail-soft layout guard; no game process."""
import copy
import json
import re
import struct
import sys
from pathlib import Path

root = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(root / 'tools/sigport'))
from sigdb_check import Resolver, parse

doc = json.loads((root / 'sigdb/symbols/client.d/render.json').read_text())
strategy = doc['symbols']['render/client.CameraWritten']['find'][0]
_, holes, length = parse(strategy['pattern'])
raw = bytearray()
for token in re.findall(r'\{[^}]+\}|\?\?|[0-9A-Fa-f]{2}', strategy['pattern']):
    if token.startswith('{'):
        name, kind = token[1:-1].split(':')
        raw.extend(struct.pack('<B' if kind == 'd8' else '<I', doc['constants'][name]['value']))
    else:
        raw.append(0 if token == '??' else int(token, 16))
assert len(raw) == length
assert raw[strategy['offset']:strategy['offset'] + 3] == bytes.fromhex('4c 8d 85')

class Image:
    text_va = 0
    def __init__(self, data):
        self.img = self.text = data

def enabled(data):
    return Resolver(Image(data), copy.deepcopy(doc)).run()[2]['render.camera']

assert enabled(raw)
assert not enabled(bytearray(length))              # unknown build
assert not enabled(raw + raw)                     # ambiguous signature
for name, kind, offset in holes:
    changed = raw.copy()
    changed[offset] ^= 1
    assert not enabled(changed), name              # each captured offset must agree with the fixed layout
print('render_sigdb: all checks passed')

# Recreate the calling pattern with one relative call, followed by its callee. A second
# match, a disagreement about the result field or a changed predicate must fail closed.
stages = json.loads((root / 'sigdb/symbols/client.d/frame-stages.json').read_text())
fixture = bytearray(64)
starts, fields = {}, {}
for key, symbol in stages['symbols'].items():
    starts[key] = len(fixture)
    for token in symbol['find'][0]['pattern'].split():
        if token.startswith('{'):
            name, kind = token[1:-1].split(':')
            fields[name] = len(fixture)
            fixture += struct.pack('<B' if kind == 'd8' else '<I', 0 if kind == 'rel32' else 8)
        else:
            fixture.append(0 if token == '??' else int(token, 16))
    fixture += bytes(16)
site = fields['stages/UsesOutput']
struct.pack_into('<i', fixture, site, starts['@stages/Predicate'] - site - 4)

def output(data):
    return Resolver(Image(data), copy.deepcopy(stages)).run()[2]['render.frame_output']

assert output(fixture)
assert not output(fixture + fixture)
for pos in (site, starts['@stages/Predicate'] + 14, fields['stages/view.output'], fields['stages/view.aa']):
    changed = fixture.copy()
    changed[pos] ^= 1
    assert not output(changed), pos
print('frame stages: changed target, predicate, AA state, output and ambiguous caller rejected')

def feature_word(data):
    return Resolver(Image(data), copy.deepcopy(stages)).run()[1]['stages/view.features']['ok']

assert feature_word(fixture)
for pos in (fields['stages/view.features'], starts['@stages/Visibility'], starts['@stages/FeatureWord']):
    changed = fixture.copy()
    changed[pos] ^= 1
    assert not feature_word(changed) and output(changed)
assert not feature_word(fixture + fixture)
print('camera cut: both feature word offsets must agree, independently of frame output')
