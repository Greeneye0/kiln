#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.render v7's world faces (faces_core.h, 0.2.0-dev.32.16): argument checks, limits, the ends, batching and the
# frame budget, culling, the depth math the shaders mirror, the depth tap's command and checks, the capability rows.
# Host only, no game, GPU or Wine.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/faces-test
mkdir -p "$out"
python3 -I - "$here/../faces.cpp" "$here/../vk.cpp" <<'PY'
import pathlib, sys
s, vk = (pathlib.Path(p).read_text() for p in sys.argv[1:])
assert 'pipeline_locked(g, f.pass, f.presents, f.output_mode, false)' in s, 'world-face pipeline ignores HDR output mode'
assert 'ring_pipeline_locked(g, f.pass, f.presents, f.output_mode)' in s, 'ring pipeline ignores HDR output mode'
assert 'const VkPipeline pipe = d.opt.rings() ? ring_pipe : face_pipe;' in s, 'a missing ring pipeline takes the faces along'
assert 'ff.output_mode = s->output_mode;' in vk, 'world faces do not receive swapchain output mode'
print('HDR world-face wiring: 4 checks passed')
PY
g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -I"$here/../../../core/abi" \
    -I"$here/../../../third_party/imgui/vulkan-headers/include" "$here/faces_test.cpp" -o "$out/faces_test"
"$out/faces_test"
