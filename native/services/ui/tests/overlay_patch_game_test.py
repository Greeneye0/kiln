#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The overlay linker on every shader module of the installed game the glow patch accepts (its model G-buffer shaders).

Reads the game's shader containers through tools/kfc (read only), writes each module under KILN_OUT, and runs
overlay_patch_cli on all of them. Expects the block to link into every module the glow patch accepts, both as the game made it
and into its glow copy, each valid SPIR-V (spirv-val, Vulkan 1.3, scalar block layout). That is what tells a game update that
changed those shaders.

  KILN_GAME=<game folder> KILN_OUT=<dir> python3 -I native/services/ui/tests/overlay_patch_game_test.py
Skipped (exit 0) when KILN_GAME is not set. Never writes under KILN_GAME."""
import hashlib
import os
import shutil
import subprocess
import sys
from pathlib import Path

sys.dont_write_bytecode = True
HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import fog_patch_tools as T  # noqa: E402


def main():
    if not os.environ.get("KILN_GAME"):
        print("SKIP overlay_patch_game_test: KILN_GAME names no game folder")
        return 0
    out = T.out_dir("overlay-patch-game-test")
    G = T.import_gpu()
    if not G.have_game():
        print(f"SKIP overlay_patch_game_test: no enshrouded.kfc in {os.environ['KILN_GAME']}")
        return 0
    exe = out / "overlay_patch_cli"
    ui = HERE.parent
    subprocess.run(["g++", "-std=c++20", "-O1", "-g", "-Wall", "-Wextra", "-Werror", "-fsanitize=address,undefined",
                    "-I", str(ui), str(HERE / "overlay_patch_cli.cpp"), str(ui / "overlay_patch.cpp"),
                    str(ui / "mesh_glow_patch.cpp"), "-o", str(exe)], check=True)
    mods, linked = out / "modules", out / "linked"
    for d in (mods, linked):
        shutil.rmtree(d, ignore_errors=True)
        d.mkdir()
    L = G.GpcLayouts()
    labels = {}
    for name in sorted(L.gpc):
        blob = L.code_blob(name)
        for label, start, count in T.modules_of(L.gpc[name]):
            code = blob[start:start + count]
            path = mods / f"{hashlib.sha1(code).hexdigest()}.spv"
            if str(path) not in labels:  # one module shared by several pipelines: one file, every label
                path.write_bytes(code)
            labels.setdefault(str(path), []).append(label)
    listfile = out / "list.txt"
    listfile.write_text("".join(f"{p}\n" for p in sorted(labels)))
    r = subprocess.run([str(exe), str(linked), str(listfile)], capture_output=True, text=True, check=True)
    rows = [line.split("\t") for line in r.stdout.splitlines()]
    print(f"game: {len(labels)} distinct modules, {len(rows)} the glow patch accepts")
    bad = 0 if rows else 1
    for path, plain, both in rows:
        name = labels[path][0]
        print(f"  {name}: {plain}; glow copy: {both}")
        for verdict, suffix in ((plain, ".linked.spv"), (both, ".glow_linked.spv")):
            if verdict != "linked":
                bad += 1
                continue
            module = linked / (Path(path).name + suffix)
            valid = T.spirv_val(module)
            if valid is None:
                print("SKIP spirv-val: not installed")
            elif not valid[0]:
                print(f"FAIL spirv-val on {name}{suffix}: {valid[1]}")
                bad += 1
    shutil.rmtree(mods, ignore_errors=True)  # the game's modules are not kept
    shutil.rmtree(linked, ignore_errors=True)
    print("overlay_patch_game_test:", "FAILED" if bad else f"OK ({len(rows)} shaders, with and without the glow)")
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())
