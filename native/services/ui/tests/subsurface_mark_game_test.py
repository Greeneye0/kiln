#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Check the four model fragments and their glow copies, reading all game modules from KILN_GAME."""
import ctypes as C
import os
from pathlib import Path
import subprocess
import sys

sys.dont_write_bytecode = True
HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import fog_patch_tools as tools  # noqa: E402

RENDERER = "renderer/renderer.gpc"
MODELS = ("Model_GBuffer_GpuCulling2_Instanced", "Model_GBuffer_GpuCulling2_Meshlet")


def setup():
    if not os.environ.get("KILN_GAME"):
        print("SKIP subsurface mark on the game's modules (set KILN_GAME)")
        sys.exit(0)
    out = tools.out_dir("subsurface-mark")
    gpu = tools.import_gpu()
    if not gpu.have_game():
        print("SKIP subsurface mark (no enshrouded.kfc in KILN_GAME)")
        sys.exit(0)
    path = out / "bridge.so"
    subprocess.run(["g++", "-std=c++20", "-O1", "-Wall", "-Wextra", "-Werror", "-shared", "-fPIC",
                    HERE / "subsurface_mark_bridge.cpp", HERE.parent / "mesh_glow_patch.cpp",
                    HERE.parent / "subsurface_mark.cpp", "-o", path], check=True)
    lib = C.CDLL(str(path))
    lib.rewrite.argtypes = [C.c_int, C.c_void_p, C.c_size_t, C.c_void_p, C.c_size_t, C.c_char_p]
    lib.reference.argtypes = [C.c_uint32, C.c_uint32, C.c_float, C.c_uint32, C.c_uint32]
    lib.reference.restype = C.c_uint64
    return gpu, gpu.GpcLayouts(), lib


def rewrite(lib, code, glow=False, required=True):
    assert len(code) % 4 == 0
    words = (C.c_uint32 * (len(code) // 4)).from_buffer_copy(code)
    result = (C.c_uint32 * (len(words) + 4096))()
    why = C.create_string_buffer(160)
    n = lib.rewrite(glow, words, len(words), result, len(result), why)
    if n > 0:
        return bytes(result)[:4 * n]
    if required:
        raise AssertionError(f"rewrite failed ({n}) {why.value.decode()}")
    return None if n == 0 else False


def models(gpc):
    for p in gpc.gpc[RENDERER]["rasterPipelines"]:
        if p["name"] in MODELS:
            for i, variant in enumerate(p["fsShaderCode"]["variants"]):
                code = gpc.module(RENDERER, {"variants": [variant]})
                yield p["name"], i, bytes(code)


def validate(code):
    subprocess.run(["spirv-val", "--target-env", "vulkan1.3", "--scalar-block-layout", "-"], input=code, check=True)


def main():
    _, gpc, lib = setup()
    expected = {code: (name, i) for name, i, code in models(gpc)}
    assert set(expected.values()) == {(p, i) for p in MODELS for i in range(2)}
    seen, patched, candidates = set(), set(), 0
    for name, resource in gpc.gpc.items():
        blob = gpc.code_blob(name)
        for label, start, count in tools.modules_of(resource):
            code = bytes(blob[start:start + count])
            if code in seen:
                continue
            seen.add(code)
            marked = rewrite(lib, code, required=code in expected)
            candidates += marked is not None
            if not marked:
                continue
            assert code in expected, f"unexpected match {label}"
            glow = rewrite(lib, code, glow=True)
            combined = rewrite(lib, glow)
            for module in (marked, combined):
                validate(module)
            patched.add(code)
            print(*expected[code], f"mark +{len(marked) - len(code)} bytes, glow + mark valid")
    assert patched == expected.keys()
    print(f"{len(seen)} distinct modules, {candidates} candidates, {len(patched)} matches, 8 copies validated")


if __name__ == "__main__":
    main()
