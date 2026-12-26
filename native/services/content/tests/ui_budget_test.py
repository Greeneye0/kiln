#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Exercise the limits writer on a private copy of each pinned client's UI heap instruction.

Run after limits_test.sh with the same KILN_OUT. No executable is launched except the host test.
"""
import hashlib
import json
import os
import subprocess
import tempfile
from pathlib import Path

import pefile

ROOT = Path(__file__).resolve().parents[4]


def main():
    clients = {p.stem for p in (ROOT / 'regmap/client').glob('*.json')}
    symbols = json.loads((ROOT / 'sigdb/symbols/client.d/limits.json').read_text())['symbols']
    pattern = bytes.fromhex(symbols['limits/UiTextureBudget']['find'][0]['pattern'])
    host = Path(os.environ['KILN_OUT']) / 'content-tests/limits-test'
    with tempfile.TemporaryDirectory() as folder:
        sample = Path(folder) / 'instruction'
        for exe in sorted(Path(os.environ['KILN_CLIENT_EXE_DIR']).glob('client-*/enshrouded.exe')):
            digest = hashlib.sha256(exe.read_bytes()).hexdigest()
            if digest not in clients:
                continue
            with pefile.PE(str(exe), fast_load=True) as pe:
                section = next(s for s in pe.sections if s.Name.startswith(b'.text'))
                data = section.get_data()
                if data.count(pattern) != 1:
                    raise ValueError(f'{exe.parent.name} expected one UI heap instruction')
                pos = data.index(pattern)
                sample.write_bytes(data[pos:pos + len(pattern)])
                print(exe.parent.name, digest, hex(section.VirtualAddress + pos), flush=True)
                subprocess.run([host], check=True, env=dict(os.environ, KILN_UI_BUDGET_SAMPLE=str(sample)))
            clients.remove(digest)
    if clients:
        raise ValueError(f'missing pinned clients {sorted(clients)}')


if __name__ == '__main__':
    main()
