#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Header checks and a runtime check of the native sample against the old context.
# kiln_world.h and kiln_abilities.h together in both orders (C11 and C++20), and each alone (C++):
# each header's program-info struct has its own name (KilnWorldProgramInfo, KilnImpactProgramInfo), KilnProgramInfo stays
# an alias of the first one's. Also the layouts of kiln_tasks.h, tasks_host.h, kiln_items_storage.h, kiln_launch.h, launch_internal.h,
# kiln_hooks.h, kiln_client.h, kiln_eml_startup.h, kiln_net.h and kiln_build.h, and the Kiln-internal hooks_protect_internal.h. Output: $KILN_OUT/core-tests (KILN_OUT
# default native/build).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../build}/core-tests
mkdir -p "$out"
cc=${CC:-$(command -v clang || command -v gcc)}
cxx=${CXX:-$(command -v clang++ || command -v g++)}
inc=(-I"$here/../abi")
n=0
"$cxx" -std=c++20 -Wall -Wextra -Werror "${inc[@]}" \
    "$here/abi_headers/native_context.cpp" -o "$out/native-context"
"$out/native-context"; n=$((n + 1))
(
  cd "$here/../../.."
  if grep -nE 'sizeof[[:space:]]*\([[:space:]]*KilnNativeContext[[:space:]]*\)' \
      docs/kiln/{native-mods,modding/native-asi}.md templates/kiln-native/mod.cpp \
      native/samples/native-{mod,raw,wrap-call}/mod.cpp native/samples/native-test/test.cpp \
      mods/samples/NativeGlidePush/mod.cpp mods/tests/{gate-priority-test/kit,station-native-test/mod}.cpp; then
    echo "Use the native context v1 prefix in mods and examples" >&2
    exit 1
  fi
)
for f in world_first.c abilities_first.c; do
    "$cc" -std=c11 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" "$here/abi_headers/$f"; n=$((n + 1))
done
for d in "" -DKILN_TEST_ABILITIES_FIRST -DKILN_TEST_ABILITIES_ONLY -DKILN_TEST_WORLD_ONLY; do
    "$cxx" -std=c++20 -Wall -Wextra -Werror -fsyntax-only $d "${inc[@]}" "$here/abi_headers/both.cpp"; n=$((n + 1))
done
# kiln.tasks v1: every size/offset/tag as C11 and C++20, and the Kiln-internal host table (src/tasks_host.h, C++ only)
"$cc" -std=c11 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" "$here/tasks_abi_test.c"; n=$((n + 1))
"$cxx" -std=c++20 -x c++ -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" "$here/tasks_abi_test.c"; n=$((n + 1))
"$cxx" -std=c++20 -x c++ -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" -I"$here/../src" -include tasks_host.h /dev/null; n=$((n + 1))
# kiln.registry v1: every size/offset/tag as C11 and C++20, with the Kiln-internal kiln.internal.registry table (Kiln.Host's)
for std in "$cc -std=c11" "$cxx -std=c++20 -x c++"; do $std -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" -DKILN_TEST_REGISTRY_HOST -I"$here/../../services/content/include" "$here/registry_abi_test.c"; n=$((n + 1)); done
# kiln.items.storage v1: every size/offset/value as C11 and C++20, with kiln_items.h first, and for Windows x64 (clang)
"$cc" -std=c11 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" "$here/abi_headers/items_storage.c"; n=$((n + 1))
"$cxx" -std=c++20 -x c++ -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" "$here/abi_headers/items_storage.c"; n=$((n + 1))
if [[ $("$cc" --version) == *clang* ]]; then
  "$cc" --target=x86_64-pc-windows-msvc -ffreestanding -std=c11 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" \
      "$here/abi_headers/items_storage.c"; n=$((n + 1))
  "$cc" --target=x86_64-pc-windows-msvc -ffreestanding -x c++ -std=c++20 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" \
      "$here/abi_headers/items_storage.c"; n=$((n + 1))
fi
# kiln.map v4 (kiln#184): the layer slots and structs, and the internal seam kiln.ui.native_image v1, as C11 and C++20 and
# for Windows x64 (clang)
"$cc" -std=c11 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" "$here/abi_headers/map_layers.c"; n=$((n + 1))
"$cxx" -std=c++20 -x c++ -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" "$here/abi_headers/map_layers.c"; n=$((n + 1))
if [[ $("$cc" --version) == *clang* ]]; then
  "$cc" --target=x86_64-pc-windows-msvc -ffreestanding -std=c11 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" \
      "$here/abi_headers/map_layers.c"; n=$((n + 1))
  "$cc" --target=x86_64-pc-windows-msvc -ffreestanding -x c++ -std=c++20 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" \
      "$here/abi_headers/map_layers.c"; n=$((n + 1))
fi
# Both mirrors depend on the clip prefix and the level view tail.
"$cc" -std=c11 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" "$here/../../services/camera/abi_asserts.h"; n=$((n + 1))
"$cxx" -x c++ -std=c++20 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" "$here/../../services/camera/abi_asserts.h"; n=$((n + 1))
# kiln.launch v1 (Kiln-internal, not in the SDK's headers): its layout asserts as C11 and C++20
"$cc" -std=c11 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" -include services/kiln_launch.h -x c /dev/null; n=$((n + 1))
"$cxx" -std=c++20 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" -include services/kiln_launch.h -x c++ /dev/null; n=$((n + 1))
# ...and its Kiln-internal table (src/launch_internal.h, C++ only)
"$cxx" -std=c++20 -x c++ -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" -I"$here/../src" -include launch_internal.h /dev/null; n=$((n + 1))
# ...and kiln.internal.owners (src/owners_internal.h, C++ only: Kiln-internal, like launch_internal.h)
"$cxx" -std=c++20 -x c++ -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" -I"$here/../src" -include owners_internal.h /dev/null; n=$((n + 1))
# kiln_native.h and kiln.native.reload (since 1.0.0): v1 prefix stays 128 bytes; hot-reload tail appends at 128
native_probe='#include <stddef.h>
#include "kiln_native.h"
#include "services/kiln_native_reload.h"
bool accepts_v1(const KilnNativeContext* ctx) { return KILN_NATIVE_CONTEXT_HAS_V1(ctx); }
#ifdef __cplusplus
#define NAT_ASSERT static_assert
#else
#define NAT_ASSERT _Static_assert
#endif
NAT_ASSERT(KILN_NATIVE_CONTEXT_V1_SIZE == 128 && offsetof(KilnNativeContext, generation) == 128, "KilnNativeContext v1 prefix stays 128 bytes");
NAT_ASSERT(offsetof(KilnNativeContext, reload_enabled) == 132 && offsetof(KilnNativeContext, token) == 136 && offsetof(KilnNativeContext, enter) == 144 && offsetof(KilnNativeContext, leave) == 152 && offsetof(KilnNativeContext, safe_point) == 160 && offsetof(KilnNativeContext, keep) == 168 && sizeof(KilnNativeContext) == 176, "KilnNativeContext hot-reload tail");
NAT_ASSERT(sizeof(KilnNativeReloadInfo) == 368 && offsetof(KilnNativeReloadInfo, retained_image_bytes) == 24 && offsetof(KilnNativeReloadInfo, id) == 40 && offsetof(KilnNativeReloadInfo, last_answer) == 105, "KilnNativeReloadInfo layout");
NAT_ASSERT(sizeof(KilnNativeReloadApi) == 56 && offsetof(KilnNativeReloadApi, count) == 8 && offsetof(KilnNativeReloadApi, poll_triggers) == 40 && offsetof(KilnNativeReloadApi, trigger_folder) == 48, "KilnNativeReloadApi layout");'
printf '%s\n' "$native_probe" | "$cc" -std=c11 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" -x c -; n=$((n + 1))
printf '%s\n' "$native_probe" | "$cxx" -std=c++20 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" -x c++ -; n=$((n + 1))
if [[ $("$cc" --version) == *clang* ]]; then
  printf '%s\n' "$native_probe" | "$cc" --target=x86_64-pc-windows-msvc -ffreestanding -std=c11 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" -x c -; n=$((n + 1))
  printf '%s\n' "$native_probe" | "$cc" --target=x86_64-pc-windows-msvc -ffreestanding -x c++ -std=c++20 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" -x c++ -; n=$((n + 1))
fi
# kiln_api.h: KilnApi.engine_host appended at 224 (232 bytes) and KilnEngineHostInfo (40 bytes), as C11 and C++20
api_probe='#include <stddef.h>
#include "kiln_api.h"
#ifdef __cplusplus
#define API_ASSERT static_assert
#else
#define API_ASSERT _Static_assert
#endif
API_ASSERT(sizeof(KilnEngineHostInfo) == 40 && offsetof(KilnEngineHostInfo, size) == 0 && offsetof(KilnEngineHostInfo, phase) == 4 && offsetof(KilnEngineHostInfo, id) == 8 && offsetof(KilnEngineHostInfo, name) == 24, "KilnEngineHostInfo layout");
API_ASSERT(offsetof(KilnApi, run_idle) == 216 && offsetof(KilnApi, engine_host) == 224 && sizeof(KilnApi) == 232, "KilnApi engine_host appended at 224");'
printf '%s\n' "$api_probe" | "$cc" -std=c11 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" -x c -; n=$((n + 1))
printf '%s\n' "$api_probe" | "$cxx" -std=c++20 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" -x c++ -; n=$((n + 1))
# kiln.hooks: the appended members' offsets and the table's size, as C11 and C++20
"$cc" -std=c11 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" -include services/kiln_hooks.h -x c /dev/null; n=$((n + 1))
"$cxx" -std=c++20 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" -include services/kiln_hooks.h -x c++ /dev/null; n=$((n + 1))
# kiln.gate.functions v1: every size, offset, constant and error code, as C11, C++20, C++23, and Windows x64 (clang),
# plus the generated C++20 typed bindings header game_functions.g.h
"$cc" -std=c11 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" "$here/abi_headers/gate_functions.c"; n=$((n + 1))
"$cxx" -std=c++20 -x c++ -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" "$here/abi_headers/gate_functions.c"; n=$((n + 1))
"$cxx" -std=c++23 -x c++ -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" "$here/abi_headers/gate_functions.c"; n=$((n + 1))
if [[ $("$cc" --version) == *clang* ]]; then
  "$cc" --target=x86_64-pc-windows-msvc -ffreestanding -std=c11 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" \
      "$here/abi_headers/gate_functions.c"; n=$((n + 1))
  "$cc" --target=x86_64-pc-windows-msvc -ffreestanding -x c++ -std=c++20 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" \
      "$here/abi_headers/gate_functions.c"; n=$((n + 1))
fi
"$cxx" -std=c++20 -x c++ -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" -include game_functions.g.h /dev/null; n=$((n + 1))
"$cxx" -std=c++23 -x c++ -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" -include game_functions.g.h /dev/null; n=$((n + 1))
for gf_hdr in "$here/../abi"/game_functions/*.g.h; do
  rel="game_functions/$(basename "$gf_hdr")"
  "$cxx" -std=c++20 -x c++ -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" -include "$rel" /dev/null; n=$((n + 1))
  "$cxx" -std=c++23 -x c++ -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" -include "$rel" /dev/null; n=$((n + 1))
done
# kiln.build: grid_for_session appended at 152 (160 bytes) and KilnBuildGridSpec's layout, as C11 and C++20
"$cc" -std=c11 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" -include services/kiln_build.h -x c /dev/null; n=$((n + 1))
"$cxx" -std=c++20 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" -include services/kiln_build.h -x c++ /dev/null; n=$((n + 1))
# kiln.ui.native_image v1 (Kiln-internal, not in the SDK's headers: kiln.map's layers read kiln-ui's native images, kiln#184):
# its static_asserts (24-byte use, 216-byte status with tiles appended at 208, 72-byte table) as C11 and C++20, and the
# same layout from a probe
ni_probe='#include <stddef.h>
#include "services/kiln_native_image.h"
#ifdef __cplusplus
#define NI_ASSERT static_assert
#else
#define NI_ASSERT _Static_assert
#endif
NI_ASSERT(sizeof(KilnNativeImageUse) == 24 && offsetof(KilnNativeImageUse, state) == 4 && offsetof(KilnNativeImageUse, height) == 16, "use");
NI_ASSERT(sizeof(KilnNativeImageStatus) == 216 && offsetof(KilnNativeImageStatus, available) == 4 && offsetof(KilnNativeImageStatus, pending) == 12 && offsetof(KilnNativeImageStatus, uploaded) == 24 && offsetof(KilnNativeImageStatus, evicted) == 32 && offsetof(KilnNativeImageStatus, tiles) == 208 && offsetof(KilnNativeImageStatus, reserved) == 212 && KILN_NATIVE_IMAGE_STATUS_V1_SIZE == 208, "status");
NI_ASSERT(offsetof(KilnNativeImageApi, pool_destroy) == 16 && offsetof(KilnNativeImageApi, release) == 32 && offsetof(KilnNativeImageApi, clear) == 40 && offsetof(KilnNativeImageApi, set_idle) == 56 && sizeof(KilnNativeImageApi) == 72, "table");
NI_ASSERT(KILN_NIMG_MISSING == 0 && KILN_NIMG_PENDING == 1 && KILN_NIMG_READY == 2 && KILN_NATIVE_IMAGE_VERSION == 1, "numbers");'
printf '%s\n' "$ni_probe" | "$cc" -std=c11 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" -x c -; n=$((n + 1))
printf '%s\n' "$ni_probe" | "$cxx" -std=c++20 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" -x c++ -; n=$((n + 1))
# kiln.render v9 (0.2.0-dev.32.28, outline-box-skip): KILN_RENDER_OUTLINE_NO_SHAPES is the next free outline flag bit (append
# only: PULSE 1, THROUGH_WALLS 2, NO_SHAPES 4); no member is added, so the table stays 312 bytes and only the version says an
# older core (which refuses unknown flags) is not talking. Members appended since without a version bump: scene surfaces at
# 312 (0.2.0-dev.33.3), the held-weapon mesh glow at 352 (0.2.0-dev.33.10), character overlays at 384 (1.0), model colours at 424
# (0.2.0-dev.33.28) and a mod's own pictures on render textures at 456 (1.0). As C11 and C++20
render_probe='#include <stddef.h>
#include "services/kiln_render.h"
#ifdef __cplusplus
#define RENDER_ASSERT static_assert
#else
#define RENDER_ASSERT _Static_assert
#endif
RENDER_ASSERT(KILN_RENDER_OUTLINE_PULSE == 1 && KILN_RENDER_OUTLINE_THROUGH_WALLS == 2 && KILN_RENDER_OUTLINE_NO_SHAPES == 4, "outline flag bits are append-only");
RENDER_ASSERT(sizeof(KilnRenderOutline) == 24 && offsetof(KilnRenderOutline, flags) == 12, "the outline request record is unchanged");
RENDER_ASSERT(KILN_RENDER_VERSION == 9 && offsetof(KilnRenderApi, gpu_frames) == 304, "v9 adds no table member");
RENDER_ASSERT(offsetof(KilnRenderApi, surface_create) == 312 && offsetof(KilnRenderApi, surface_status) == 344, "scene surfaces are appended at 312 (0.2.0-dev.33.3)");
RENDER_ASSERT(sizeof(KilnRenderSurface) == 128 && sizeof(KilnRenderLitSurface) == 136 && offsetof(KilnRenderSurfaceInfo, reserved) == 20 && sizeof(KilnRenderSurfaceInfo) == 160, "surface lighting keeps the 33.x prefix");
RENDER_ASSERT(offsetof(KilnRenderApi, glow_set) == 352 && offsetof(KilnRenderApi, glow_status) == 376, "the held-weapon mesh glow is appended at 352 (0.2.0-dev.33.10)");
RENDER_ASSERT(offsetof(KilnRenderApi, overlay_image_create) == 384 && offsetof(KilnRenderApi, overlay_status) == 416, "character overlays are appended at 384 (1.0)");
RENDER_ASSERT(sizeof(KilnRenderOverlayLayer) == 64 && offsetof(KilnRenderOverlayLayer, start_ms) == 48 && sizeof(KilnRenderOverlayStatus) == 192 && KILN_RENDER_OVERLAY_FADE == 1u, "overlay records");
RENDER_ASSERT(offsetof(KilnRenderApi, model_colors_set) == 424 && offsetof(KilnRenderApi, model_colors_status) == 448 && offsetof(KilnRenderApi, model_colors_status) + sizeof(void*) == 456, "model colours are appended at 424 (0.2.0-dev.33.28)");
RENDER_ASSERT(offsetof(KilnRenderApi, texture_set_pixels) == 456 && offsetof(KilnRenderApi, texture_reads) == 472 && offsetof(KilnRenderApi, surface_probe) == 480 && offsetof(KilnRenderApi, stages_watch) == 496 && offsetof(KilnRenderApi, mesh_draw) == 512 && offsetof(KilnRenderApi, mesh_material) == 528 && offsetof(KilnRenderApi, texture_photo) == 536 && offsetof(KilnRenderApi, terrain_watch) == 544 && offsetof(KilnRenderApi, terrain_read) == 552 && offsetof(KilnRenderApi, camera_photo) == 560 && sizeof(KilnRenderPhoto) == 48 && sizeof(KilnRenderTextureReads) == 24, "pictures of a mod on a texture are appended at 456 (1.0) with probes, frame watches, meshes, photos and terrain");
RENDER_ASSERT(KILN_RENDER_OUTLINE_COPY == 8 && offsetof(KilnRenderApi, outline_set_color) == 568 && offsetof(KilnRenderApi, outline_color) == 576 && offsetof(KilnRenderApi, outline_colors) == 584 && offsetof(KilnRenderApi, outline_copy) == 592, "outline colours and copies are appended at 568 (1.0)");
RENDER_ASSERT(offsetof(KilnRenderApi, view_room) == 600 && sizeof(KilnRenderViews) == 288 && offsetof(KilnRenderViews, detail) == 56 && offsetof(KilnRenderViews, terrain_bytes) == 256, "the room for a second view is appended at 600 (1.0)");
RENDER_ASSERT(sizeof(KilnRenderMeshTexture) == 304 && offsetof(KilnRenderMeshTexture, view) == 48 && offsetof(KilnRenderMeshTexture, detail) == 176 && sizeof(KilnRenderWork) == 208 && offsetof(KilnRenderWork, pairs) == 200 && offsetof(KilnRenderWork, gpu_ns) == 16 && offsetof(KilnRenderWork, view_frame) == 56 && offsetof(KilnRenderWork, detail) == 72 && offsetof(KilnRenderApi, mesh_texture) == 608 && offsetof(KilnRenderApi, mesh_texture_read) == 616 && offsetof(KilnRenderApi, work_read) == 624 && offsetof(KilnRenderApi, work_read) + sizeof(void*) == 632, "pictures on meshes and the cost of a frame are appended at 608 (1.0): 632 bytes");
RENDER_ASSERT(sizeof(KilnRenderView) == 232 && sizeof(KilnRenderViewState) == 360 && offsetof(KilnRenderApi, view_set) == 632 && offsetof(KilnRenderApi, view_read) == 640 && sizeof(KilnRenderApi) == 648, "second views are appended at 632 (1.0): 648 bytes");
RENDER_ASSERT(sizeof(KilnRenderOutlineColor) == 24 && sizeof(KilnRenderOutlineColors) == 184 && sizeof(KilnRenderOutlineCopy) == 176 && KILN_RENDER_COPY_OFF == 6, "outline colour and copy records");'
printf '%s\n' "$render_probe" | "$cc" -std=c11 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" -x c -; n=$((n + 1))
printf '%s\n' "$render_probe" | "$cxx" -std=c++20 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" -x c++ -; n=$((n + 1))
# ...and kiln.internal.entry (src/entry_internal.h, C++ only: Kiln-internal)
"$cxx" -std=c++20 -x c++ -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" -I"$here/../src" -include entry_internal.h /dev/null; n=$((n + 1))
# ...and kiln.internal.hooks (src/hooks_protect_internal.h, C++ only: Kiln-internal, like launch_internal.h)
"$cxx" -std=c++20 -x c++ -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" -I"$here/../src" -include hooks_protect_internal.h /dev/null; n=$((n + 1))
# kiln.eml.startup v1 (Kiln-internal, not in the SDK's headers): the probe's size, offset, width, enum and signature
# asserts and its table extent checks, built and run as C11 and as C++20 (C++ with the archive header included first),
# and its layout part compile-only for Windows x64 in both languages (when cc is clang)
"$cc" -std=c11 -Wall -Wextra -Werror "${inc[@]}" "$here/abi_headers/eml_startup.c" -o "$out/eml-startup-c"
"$out/eml-startup-c" >/dev/null; n=$((n + 1))
"$cxx" -x c++ -std=c++20 -Wall -Wextra -Werror -DPROBE_ARCHIVE_FIRST "${inc[@]}" "$here/abi_headers/eml_startup.c" \
    -o "$out/eml-startup-cpp"
"$out/eml-startup-cpp" >/dev/null; n=$((n + 1))
rm -f "$out/eml-startup-c" "$out/eml-startup-cpp"
if [[ $("$cc" --version) == *clang* ]]; then  # no pipe: grep -q under pipefail can SIGPIPE cc and skip this
  for lang in c c++; do
    standard=c11; [[ $lang == c++ ]] && standard=c++20
    "$cc" --target=x86_64-pc-windows-msvc -x "$lang" -std="$standard" -ffreestanding -Wall -Wextra -Werror \
        -DPROBE_LAYOUT_ONLY "${inc[@]}" -fsyntax-only "$here/abi_headers/eml_startup.c"; n=$((n + 1))
  done
fi
# kiln.client and kiln.net in both forms. The core's view: the building input members appended at 56 (80 bytes in all)
# and the Steam peer-to-peer messages members appended at 128 (184 bytes), with their records, as C11 and C++20. The SDK's
# view (managed/Kiln.Sdk/Kiln.Sdk.csproj leaves out every "kiln-internal begin" ... "kiln-internal end" block of the ABI
# headers): since 0.2.0-dev.30.3 neither header has such a block (building input and the Steam members are public), so
# the SDK's kiln.client table is the core's 80 bytes with building_input_cancel its last member, and its kiln.net table
# the core's 184 bytes with steam_accept its last member, each file the core's, as C11 and C++20.
pub=$out/sdk-abi
rm -rf "$pub" && cp -r "$here/../abi" "$pub"
strip_internal() {  # the SDK's rule: a block from its begin line to its end line, both included; never nested
  awk '/^[[:space:]]*(\/\*|\/\/)[[:space:]]*kiln-internal begin/ { if (skip) exit 1; skip = 1; next }
       /^[[:space:]]*(\/\*|\/\/)[[:space:]]*kiln-internal end/ { if (!skip) exit 1; skip = 0; next }
       !skip { print } END { if (skip) exit 1 }' "$1"
}
check_view() {  # header, the names only the core's view may hold, size test, C and C++
  local h=$1 names=$2 sizes=$3
  "$cc" -std=c11 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" -include "services/$h" -x c /dev/null; n=$((n + 1))
  "$cxx" -std=c++20 -Wall -Wextra -Werror -fsyntax-only "${inc[@]}" -include "services/$h" -x c++ /dev/null; n=$((n + 1))
  strip_internal "$here/../abi/services/$h" > "$pub/services/$h" ||
    { echo "abi headers: FAIL $h's kiln-internal blocks do not pair up" >&2; exit 1; }
  local pattern=kiln-internal
  [[ -n $names ]] && pattern="$pattern|$names"
  if grep -n -E "$pattern" "$pub/services/$h" || ! cat -s "$pub/services/$h" | cmp -s - "$pub/services/$h"; then
    echo "abi headers: FAIL $h without its kiln-internal blocks still has internal text or a doubled blank line" >&2
    exit 1
  fi
  local probe
  probe=$(printf '#include <stddef.h>\n#include "services/%s"\n#ifdef __cplusplus\n#define KILN_TEST_ASSERT static_assert\n#else\n#define KILN_TEST_ASSERT _Static_assert\n#endif\n%s\n' "$h" "$sizes")
  printf '%s\n' "$probe" | "$cc" -std=c11 -Wall -Wextra -Werror -fsyntax-only -I"$pub" -x c -; n=$((n + 1))
  printf '%s\n' "$probe" | "$cxx" -std=c++20 -Wall -Wextra -Werror -fsyntax-only -I"$pub" -x c++ -; n=$((n + 1))
}
check_view kiln_client.h '' \
  'KILN_TEST_ASSERT(sizeof(KilnClientApi) == 80, "the SDK kiln.client table is 80 bytes"); KILN_TEST_ASSERT(offsetof(KilnClientApi, building_input_submit) == 56, "building input ships"); KILN_TEST_ASSERT(offsetof(KilnClientApi, building_input_cancel) == 72, "building_input_cancel is its last member"); KILN_TEST_ASSERT(sizeof(KilnBuildingInput) == 112, "with its record");'
cmp -s "$here/../abi/services/kiln_client.h" "$pub/services/kiln_client.h" ||
  { echo "abi headers: FAIL the SDK's kiln_client.h is not the core's (it has no kiln-internal block)" >&2; exit 1; }
n=$((n + 1))
check_view kiln_net.h '' \
  'KILN_TEST_ASSERT(sizeof(KilnNetApi) == 184, "the SDK kiln.net table is 184 bytes"); KILN_TEST_ASSERT(offsetof(KilnNetApi, steam_status) == 128, "the Steam members ship"); KILN_TEST_ASSERT(offsetof(KilnNetApi, steam_accept) == 176, "steam_accept is its last member"); KILN_TEST_ASSERT(sizeof(KilnSteamMessagesStatus) == 48 && sizeof(KilnSteamMessageInfo) == 24, "with their records");'
cmp -s "$here/../abi/services/kiln_net.h" "$pub/services/kiln_net.h" ||
  { echo "abi headers: FAIL the SDK's kiln_net.h is not the core's (it has no kiln-internal block)" >&2; exit 1; }
n=$((n + 1))
check_view kiln_visuals.h '' \
  'KILN_TEST_ASSERT(sizeof(KilnVisualsApi) == 184, "the SDK kiln.visuals table with portable model bounds, body shapes, creature models and placed parts"); KILN_TEST_ASSERT(offsetof(KilnVisualsApi, set) == 8 && offsetof(KilnVisualsApi, status) == 56 && offsetof(KilnVisualsApi, set_ex) == 64 && offsetof(KilnVisualsApi, get_effective_ex) == 80 && offsetof(KilnVisualsApi, creature_attachments) == 88 && offsetof(KilnVisualsApi, creature_drawables) == 96 && offsetof(KilnVisualsApi, hide_attachments) == 112 && offsetof(KilnVisualsApi, model_bounds) == 120 && offsetof(KilnVisualsApi, body_shapes) == 128 && offsetof(KilnVisualsApi, creature_models) == 136 && offsetof(KilnVisualsApi, creature_model_state) == 144 && offsetof(KilnVisualsApi, model_guid) == 152 && offsetof(KilnVisualsApi, placed_part_defs) == 160 && offsetof(KilnVisualsApi, placed_parts) == 168 && offsetof(KilnVisualsApi, placed_part_state) == 176 && sizeof(KilnVisualsModelBox) == 24 && sizeof(KilnVisualsBodyShape) == 16, "visuals table layout"); KILN_TEST_ASSERT(sizeof(KilnVisualsAttachment) == 232 && sizeof(KilnVisualsAttachmentList) == 24, "with the attachment records"); KILN_TEST_ASSERT(sizeof(KilnVisualsPlacedPartDef) == 56 && sizeof(KilnVisualsPlacedPart) == 24 && sizeof(KilnVisualsPlacedPartState) == 32, "with the records of placed parts"); KILN_TEST_ASSERT(sizeof(KilnVisualOverride) == 32 && sizeof(KilnVisualsStatus) == 148, "with their records");'
cmp -s "$here/../abi/services/kiln_visuals.h" "$pub/services/kiln_visuals.h" ||
  { echo "abi headers: FAIL the SDK's kiln_visuals.h is not the core's (it has no kiln-internal block)" >&2; exit 1; }
n=$((n + 1))
check_view kiln_preview.h '' \
  'KILN_TEST_ASSERT(KILN_PREVIEW_VERSION == 2, "kiln.preview v2"); KILN_TEST_ASSERT(offsetof(KilnPreviewApi, status) == 48 && offsetof(KilnPreviewApi, status) + sizeof(void*) == 56, "v1 prefix stays 56 bytes"); KILN_TEST_ASSERT(offsetof(KilnPreviewApi, set_rotation) == 56 && offsetof(KilnPreviewApi, create_entity) == 64 && offsetof(KilnPreviewApi, local_silhouette) == 72 && sizeof(KilnPreviewApi) == 80, "v2 rotation, entity and optional silhouette tail");'
cmp -s "$here/../abi/services/kiln_preview.h" "$pub/services/kiln_preview.h" ||
  { echo "abi headers: FAIL the SDK's kiln_preview.h is not the core's (it has no kiln-internal block)" >&2; exit 1; }
n=$((n + 1))
check_view kiln_profile.h '' \
  'KILN_TEST_ASSERT(KILN_PROFILE_VERSION == 1 && KILN_PROFILE_API_V1_SIZE == 88, "kiln.profile v1 prefix stays 88 bytes"); KILN_TEST_ASSERT(offsetof(KilnProfileApi, json) == 80 && offsetof(KilnProfileApi, known_mods) == 88 && sizeof(KilnProfileApi) == 96, "known_mods appended at 88");'
cmp -s "$here/../abi/services/kiln_profile.h" "$pub/services/kiln_profile.h" ||
  { echo "abi headers: FAIL the SDK's kiln_profile.h is not the core's (it has no kiln-internal block)" >&2; exit 1; }
n=$((n + 1))
# no ABI header has a kiln-internal block (the SDK would strip it from every header the same way; a new one needs its SDK
# view check here)
if grep -l -E 'kiln-internal (begin|end)' "$here/../abi"/*.h "$here/../abi"/services/*.h; then
  echo "abi headers: FAIL a kiln-internal block in an ABI header (add its SDK view check here)" >&2; exit 1
fi
n=$((n + 1))
rm -rf "$pub"
echo "abi headers: PASS $n checks (kiln_world.h and kiln_abilities.h together in both orders, C and C++; each alone; kiln_tasks.h, tasks_host.h; kiln_registry.h, kiln_registry_host.h; kiln_items_storage.h as C and C++, Windows x64; kiln_launch.h, launch_internal.h; kiln_hooks.h, hooks_protect_internal.h; entry_internal.h; kiln_eml_startup.h run as C and C++, Windows x64 layout; kiln_build.h as C11 and C++20; kiln_native_image.h as C11 and C++20; kiln_render.h's outline flags and v9 table as C11 and C++20; kiln_client.h, kiln_net.h, kiln_visuals.h and kiln_preview.h whole in the core's view and the SDK's)"
