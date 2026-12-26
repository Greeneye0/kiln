#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Verify the native panel guide's field paths in client executables read as data."""
import os
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/kfc"))
from kfc import refl  # noqa: E402

CASES = {
    'namedStyles.defaultStyle': 'keen::UiCharacterStyle',
    'namedStyles.defaultStyleOutline': 'keen::UiCharacterStyle',
    'namedStyles.menu.header1': 'keen::UiCharacterStyle',
    'namedStyles.menu.header1.color.value': 'keen::Color',
    'namedStyles.defaultStyle.fontSize': 'keen::float32',
    'preGame.playSelectTopRowTileSize': 'keen::float2',
    'menu.basicWidgetColorHighlighted': 'keen::UiColor',
    'menu.fancyBox.frameColor': 'keen::UiColor',
    'menu.fancyBox.frame.border.left': 'keen::float32',
    'menu.button.standaloneSmall.background.image': 'keen::UiImageReference',
    'primitives.gradients.alphaToLeftRight.image': 'keen::UiImageReference',
    'primitives.separatorLineHorizontal.image': 'keen::UiImageReference',
    'fontSizes.small': 'keen::float32',
}


def check(exe):
    db = refl.TypeDb.from_exe(str(exe), cache=False)
    for path, kind in CASES.items():
        t = db.by_name['keen::FbUiBundle']
        for step in path.split('.'):
            fields = {f['name']: f for f in db.all_fields(t)}
            if step not in fields:
                raise ValueError(f'{path}: no {step} on {t["name"]}')
            f = fields[step]
            leaf = db.by_name[f['type']]
            if f['offset'] + leaf['size'] > t['size']:
                raise ValueError(f'{path}: {step} outside {t["name"]}')
            t = leaf
        if t['name'] != kind:
            raise ValueError(f'{path}: expected {kind}, found {t["name"]}')
    print(f'PASS {exe.parent.name} {len(CASES)} native panel bundle paths', flush=True)


if __name__ == '__main__':
    files = list(Path(os.environ['KILN_CLIENT_EXE_DIR']).glob('client-*/enshrouded.exe'))
    if not files:
        sys.exit('No client copies found')
    for file in sorted(files, reverse=True):
        check(file)
