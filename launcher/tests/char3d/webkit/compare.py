#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Compares the WebKitGTK renders (harness.py) with Chromium's of the same presets (tests/char3d-real.spec.ts's art-NN.png
and art-NN-body.png) and with each other (KTX2 vs the 8-bit pictures): the mean colour difference (sRGB bytes) over the
pixels where either shows the character, the share of pixels off by more than 24, and a side-by-side sheet per preset.

  compare.py OUT CHROMIUM_DIR TAG [TAG...]   writes OUT/compare.json and OUT/compare-NN.png
"""
import glob, json, os, sys

import numpy as np
from PIL import Image


def load(p):
    return np.asarray(Image.open(p).convert('RGB'), dtype=np.int16) if os.path.exists(p) else None


def diff(a, b):
    if a is None or b is None or a.shape != b.shape:
        return None
    bg = np.median(np.concatenate([a[:4].reshape(-1, 3), a[-4:].reshape(-1, 3)]), axis=0)  # the backdrop's colour at the edges
    fg = (np.abs(a - bg).sum(2) > 30) | (np.abs(b - bg).sum(2) > 30)
    d = np.abs(a - b).mean(2)
    return {'mean': round(float(d[fg].mean()), 2) if fg.any() else 0.0, 'over24': round(float((d[fg] > 24).mean()), 4) if fg.any() else 0.0,
            'meanAll': round(float(d.mean()), 2)}


def main():
    out, chromium, tags = sys.argv[1], sys.argv[2], sys.argv[3:]
    rows = {}
    for n in range(1, 26):
        nn = f'{n:02d}'
        r = {}
        for view in ('', '-body'):
            ref = load(f'{chromium}/art-{nn}{view}.png')
            pics = {t: load(f'{out}/art-{nn}-{t}{view}.png') for t in tags}
            for t, p in pics.items():
                r[f'{t}{view} vs chromium'] = diff(p, ref)
            for i, t in enumerate(tags):
                for u in tags[i + 1:]:
                    r[f'{t}{view} vs {u}{view}'] = diff(pics[t], pics[u])
            if view == '' and ref is not None and any(p is not None for p in pics.values()):
                strip = [ref] + [p for p in pics.values() if p is not None]
                h = max(x.shape[0] for x in strip)
                sheet = np.concatenate([np.pad(x, ((0, h - x.shape[0]), (0, 4), (0, 0))) for x in strip], axis=1).astype(np.uint8)
                Image.fromarray(sheet).save(f'{out}/compare-{nn}.png')
        rows[nn] = r
    keys = sorted({k for r in rows.values() for k in r})
    summary = {}
    for k in keys:
        v = [r[k]['mean'] for r in rows.values() if r.get(k)]
        summary[k] = {'presets': len(v), 'mean': round(sum(v) / len(v), 2) if v else None, 'max': max(v) if v else None}
    json.dump({'labels': ['chromium'] + tags, 'summary': summary, 'presets': rows}, open(f'{out}/compare.json', 'w'), indent=1)
    for k, s in summary.items():
        print(f'{k}: {s}')


if __name__ == '__main__':
    main()
