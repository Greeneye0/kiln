#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Scan the installed shader containers and validate both DeferredLighting variants."""
from array import array
import hashlib
import os
from pathlib import Path
import subprocess
import sys
import tempfile

sys.dont_write_bytecode = True
HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import fog_patch_tools as tools  # noqa: E402


def instructions(path):
    words = array("I", path.read_bytes())
    at = 5
    result = []
    while at < len(words):
        n = words[at] >> 16
        assert n and at + n <= len(words)
        result.append([words[at] & 65535, *words[at+1:at+n]])
        at += n
    return words[3], result


def check_original(original, patched):
    """Remove added instructions and follow the unmarked edge of each edit.
    This must recover every instruction, operand and decoration in order."""
    bound, before = instructions(original)
    _, after = instructions(patched)
    body = next(i for i, x in enumerate(before) if x[0] == 54)  # OpFunction
    assert before[:body] == after[:body]
    restored, unmarked, guards = [], {}, {}
    changed = set()
    label = 0
    for x in after[body:]:
        op = x[0]
        if op == 248:  # OpLabel
            label = x[1]
        if op == 250 and x[2] >= bound and label < bound:  # OpBranchConditional
            guards[x[3]] = (label, x[1])
        # All added instructions define a fresh id or branch to fresh labels.
        if op in (246, 247, 248, 249):
            added = x[1] >= bound
        elif op in (250, 251):
            added = x[2] >= bound
        else:
            added = op not in (56, 62, 99, 224, 253, 255) and x[2] >= bound
        if added:
            if op == 169 and x[5] < bound:  # OpSelect
                unmarked[x[2]] = x[5]
            if op == 166 and x[3] < bound:  # OpLogicalOr
                unmarked[x[2]] = x[3]
            if op == 245 and label in guards:  # OpPhi
                assert x[4] == guards[label][0] and len(x) == 7
                unmarked[x[2]], unmarked[label] = x[3], x[4]
            continue
        for k, value in enumerate(x[1:], 1):
            if value in unmarked:
                changed.add(value)
                x[k] = unmarked[value]
        restored.append(x)
    assert len(guards) == 3 and len({cond for _, cond in guards.values()}) == 1
    assert len(changed) >= 6  # glow, translucency, sun test, two sums, culling threshold
    assert before[body:] == restored, "game instruction or operand changed on the unmarked path"


def main():
    if not os.environ.get("KILN_GAME") or not tools.import_gpu().have_game():
        print("SKIP subsurface lighting on game modules (set KILN_GAME to the game folder)")
        return
    out = tools.out_dir("subsurface-lighting-game-test")
    cli = out / "patch"
    subprocess.run(["g++", "-std=c++20", "-Wall", "-Wextra", "-Werror", "-O1", "-g", "-fsanitize=address,undefined",
                    "-fno-sanitize-recover=all", HERE / "subsurface_lighting_cli.cpp", HERE.parent / "subsurface_lighting.cpp",
                    "-o", cli], check=True)
    layouts = tools.import_gpu().GpcLayouts()
    with tempfile.TemporaryDirectory(dir=out) as folder:
        labels = {}
        for name in sorted(layouts.gpc):
            blob = layouts.code_blob(name)
            for label, start, count in tools.modules_of(layouts.gpc[name]):
                data = blob[start:start + count]
                path = Path(folder) / (hashlib.sha256(data).hexdigest() + ".spv")
                if path not in labels:
                    path.write_bytes(data)
                labels.setdefault(path, []).append(label)
        scan = subprocess.run([cli, "--candidates"], input="".join(f"{p}\n" for p in labels),
                              text=True, capture_output=True, check=True)
        paths = [Path(p) for p in scan.stdout.splitlines()]
        print(f"{len(labels)} distinct modules, {len(paths)} candidates", [labels[p] for p in paths], flush=True)
        for variant in range(2):
            if len(paths) != 2 or not any(label.endswith(f":DeferredLighting:cs:v{variant}") for p in paths for label in labels[p]):
                sys.exit(f"expected only the two DeferredLighting variants, missing or ambiguous v{variant}")
        for path in paths:
            for option in ([], ["--no-neighbours"], ["--unmarked"]):
                target = Path(folder) / "patched.spv"
                subprocess.run([cli, *option, path, target], check=True)
                check_original(path, target)
                if not option:
                    print(f"patched sha256={hashlib.sha256(target.read_bytes()).hexdigest()}")
                check = tools.spirv_val(target)
                if not check or not check[0]:
                    sys.exit(check[1] if check else "spirv-val required for installed lighting test")
        print("Original instructions preserved. Both variants and timing options passed spirv-val (Vulkan 1.3, scalar layout)")


if __name__ == "__main__":
    main()
