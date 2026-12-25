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
# The glue's world-capture wiring (render_texture.cpp is not host-compilable: it records into the game's command buffer).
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
# a world capture on a texture holding a presented picture keeps showing it (and reading it back) until the first world
# copy is published; refused or stopped before one, the presented record is the texture's again: never Ready and blank
begin, end_ = body('void frame_begin(const Frame& f) {'), body('void frame_end(uint64_t serial, bool submitted) {')
check('g->held = old;' in begin and 't.gpu = g = held;' in begin, 'a world capture drops the presented picture it replaces')
check('if (g->held) retire_locked(std::exchange(g->held, nullptr));' in end_ and
      'if (g->held) retire_locked(std::exchange(g->held, nullptr));' in body('void retire_locked(Gpu* g) {'),
      'a published or retired world record keeps the presented picture it held')
for sig in ('bool surface_source(KilnHandle texture, SurfaceSource* out) {', 'KilnResult KILN_CALL read(KilnHandle texture,',
            'KilnResult KILN_CALL info(KilnHandle texture,'):
    check('g->world && g->shown < 0 && g->held) g = g->held;' in body(sig), f'{sig.split("(")[0]} ignores the presented picture held')
# scene surfaces sample the overlay's external texture set (its own view): a presented texture makes no second view that
# nothing reads, and surface_source does not gate on one
source = body('bool surface_source(KilnHandle texture, SurfaceSource* out) {')
check('&g->view' not in src and 'g->view' not in source, 'a presented texture still makes a sampled view nothing reads')
# the pixel upload (1.0, #440): uploads ride the capture schedule, are recorded into the overlay frame and published
check('if (job.upload)' in rec, 'record() does not dispatch pixel uploads')
check('g->world || g->pixels ||' in rec, 'a capture does not retire a pixel record before blitting into it')
check('set_publish(' in end_ and 'pix_writing' in end_, 'frame_end() does not publish pixel uploads')
up = body('bool record_upload(const Frame& f, const krtex::Job& job, krtex::Texture* t, Fns* fn, std::vector<krtex::Retired>& ended) {')
check('upload_refusal(g_backend, why)' in up and 'vkCmdCopyBufferToImage(' in up, 'record_upload() does not refuse or copy')
check('use_done(g->pix_record_serial)' in up, 'record_upload does not wait for the in-flight staging copy')
check('g->mip_levels);' in up, 'the upload barriers do not cover the whole mip chain')
check('vkFlushMappedMemoryRanges' in up, 'the staging flush (host write, device read) is missing')
check('X(vkCmdCopyBufferToImage)' in src, 'the upload copy function is not loaded on the device')
check('image_decode_png(png, size' in src and 'g_core.set_pixels(' in src, 'set_png() does not decode and queue')
print(f'render texture glue: {n} checks passed')
PY
