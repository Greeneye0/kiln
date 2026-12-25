#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.render v6's render textures (render_texture_core.h, 0.2.0-dev.32.14): limits, refusals, the capture budget, the
# ends and read-back conversion. Host only, no game, GPU or Wine.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/render-texture-test
mkdir -p "$out"
g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -I"$here/../../../core/abi" \
    -I"$here/../../../third_party/imgui/vulkan-headers/include" "$here/render_texture_test.cpp" -o "$out/render_texture_test"
"$out/render_texture_test"
# The glue itself (render_texture.cpp) over a fake Vulkan driver, the real external texture registry and vk.cpp's frame
# order: pictures a mod sets beside captures, memory, frames in flight, ends, mods' threads. Again under ThreadSanitizer.
glue=(g++ -std=c++20 -O1 -g -Wall -Wextra -Wno-unused-function -Wno-missing-field-initializers -pthread '-D__declspec(x)=' -I"$here/stubs" -I"$here/.."
    -I"$here/../../../core/abi" -I"$here/../../../third_party/imgui" -I"$here/../../../third_party/imgui/vulkan-headers/include"
    "$here/render_texture_glue_test.cpp")
"${glue[@]}" -fsanitize=address,undefined -o "$out/render_texture_glue_test" &
"${glue[@]}" -fsanitize=thread -o "$out/render_texture_glue_tsan_test"
wait $!
"$out/render_texture_glue_test"
"$out/render_texture_glue_tsan_test" threads
# The glue's world-capture wiring, read from the source.
python3 -I - "$here/../render_texture.cpp" <<'PY'
import pathlib, sys
src = pathlib.Path(sys.argv[1]).read_text()
n = 0
def check(ok, what):
    global n
    assert ok, what
    n += 1
def body(signature):
    i = src.index(signature)
    return src[i:src.index('\n}\n', i)]
due, rec, world = body('bool due() {'), body('bool record(const Frame& f) {'), body('uint32_t record_world(VkCommandBuffer cb')
# a world copy is published only by a submitted overlay frame: a frame with nothing else to draw (no Kiln window, no
# presented capture, no face or surface) is still submitted for it, and for a retired record's copy in flight
check('bool world_submit_locked() {' in src, 'no world_submit_locked: nothing asks for a frame that publishes a world copy')
submit = body('bool world_submit_locked() {')
check('g_core.world_unpublished()' in submit and 'copy_guard' in submit, 'world_submit_locked misses a publication or a copy in flight')
check('world_submit_locked()' in due, 'no overlay frame is asked for a world copy waiting for its publication')
check('return any || world_submit_locked();' in rec, 'an overlay frame that only publishes a world copy is not submitted')
# the overlay's failure stops CPU recording on the game's executor thread (vk_work_gate.h, as faces.cpp copy_depth)
check('vkwork::gate.enter()' in world and world.index('vkwork::gate.enter()') < world.index('std::lock_guard lk(g_rt_mu)'),
      "the world copy records without the overlay's stop gate")
# a presented capture that replaces a world record abandons its unpublished copy (it would publish a picture never shown)
check('if (g->world) t->world_pending = false;' in rec, 'a world copy abandoned by a presented capture still publishes')
# what a texture shows until its next picture is in is the record it holds: every reader of it asks showing() (what they
# answer then: render_texture_glue_test.cpp and vk_oom_test.cpp)
for sig in ('bool texture_sample(KilnHandle image, uint64_t* tex_id) {', 'bool surface_source(KilnHandle texture, SurfaceSource* out) {',
            'KilnResult KILN_CALL read(KilnHandle texture,', 'KilnResult KILN_CALL info(KilnHandle texture,'):
    check('showing(' in body(sig), f'{sig.split("(")[0]} ignores the picture held')
# scene surfaces sample the overlay's external texture set (its own view): a presented texture makes no second view that
# nothing reads, and surface_source does not gate on one
source = body('bool surface_source(KilnHandle texture, SurfaceSource* out) {')
check('&g->view' not in src and 'g->view' not in source, 'a presented texture still makes a sampled view nothing reads')
print(f'render texture glue: {n} checks passed')
PY
