#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.render's rings on the scene (KILN_RENDER_FACES_RINGS), drawn on a real graphics chip: the shipped shaders, pipeline
# and push constants (cut out of faces.cpp) over a made-up scene depth, read back and compared with where the line belongs.
# Also checks faces and textured pictures with scene_surface.cpp's real pipeline, depth set and sampler.
# No window, no game. Not part of run.sh (a machine without a graphics chip has nothing to test); run it by hand:
#   tools/run exec <worktree> --need gpu -- bash native/services/ui/tests/rings_gpu_test.sh [folder for pictures [cost]]
# "cost" also measures what full-screen faces and rings cost there; RINGS_GPU=1 takes the second graphics chip.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/rings-gpu-test
mkdir -p "$out"
python3 -I - "$here/../faces.cpp" "$out/rings_under_test.inc" <<'PY'
import pathlib, sys
s = pathlib.Path(sys.argv[1]).read_text()
def cut(a, b): return s[s.index(a):s.index(b, s.index(a))]
pathlib.Path(sys.argv[2]).write_text('\n'.join([
    cut('struct Push {', 'struct CopyPush'),
    cut('constexpr uint32_t kRingPipe', "// A batch's faces in a host-visible buffer"),
    cut('struct Pick {', 'Pick pick_locked('),
    cut('Push push_of(', "// The overlay's device's objects"),
]))
s = pathlib.Path(sys.argv[1]).with_name('scene_surface.cpp').read_text()
pathlib.Path(sys.argv[2]).with_name('surface_under_test.inc').write_text('\n'.join([
    cut('template <typename T>\nT device_fn(', 'std::mutex g_gpu_mu;'),
    'std::atomic<bool> g_has_retired{false};',
    cut('void free_probe(Gpu* g, ProbeCopy& copy)', 'void collect_locked(Gpu* g)'),
]))
PY
g++ -std=c++20 -O1 -g -Wall -Wextra -Wno-missing-field-initializers -I"$out" -I"$here/../../../core/abi" \
    -I"$here/../../../third_party/imgui/vulkan-headers/include" "$here/rings_gpu_test.cpp" -o "$out/rings_gpu_test" -ldl
# The loader logs validation errors without changing the process exit code.
"$out/rings_gpu_test" "${1:-}" "${2:-}" 2>&1 | tee "$out/rings_gpu.log"
if grep -q 'Validation Error:' "$out/rings_gpu.log"; then exit 1; fi
