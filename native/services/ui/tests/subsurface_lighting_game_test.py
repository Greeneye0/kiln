#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Scan the installed shader containers and validate both DeferredLighting variants."""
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
                check = tools.spirv_val(target)
                if not check or not check[0]:
                    sys.exit(check[1] if check else "spirv-val required for installed lighting test")
        print("Both lighting variants and both timing options passed spirv-val (Vulkan 1.3, scalar layout)")


if __name__ == "__main__":
    main()
