#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Production present/recreate/draw paths + ImGui/face GPU code, fake driver, no game or Windows DLL.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/ui-vk-vsync-test
mkdir -p "$out"
imgui=$here/../../../third_party/imgui
src=$here/..
test=$here/vk_vsync_test.cpp
# Optional red run against a revision, without resetting or modifying this worktree. The backend is unchanged by this fix.
if [[ -n ${KILN_VSYNC_BASE:-} ]]; then
    python3 -I - "$here" "$out" "$KILN_VSYNC_BASE" <<'PY'
import pathlib, shutil, subprocess, sys
here, out = map(pathlib.Path, sys.argv[1:3])
repo = here.parents[3]
ui = out / 'baseline/native/services/ui'
(ui / 'tests').mkdir(parents=True, exist_ok=True)
for path in (here.parent).glob('*.h'):
    shutil.copy2(path, ui / path.name)
for name in ['faces.cpp', 'render_texture.cpp']:
    shutil.copy2(here.parent / name, ui / name)
for name in ['vk_vsync_test.cpp', 'vk_oom_test.cpp']:
    shutil.copy2(here / name, ui / 'tests' / name)
for name in ['vk.cpp', 'vk_external.h', 'vk_swap_resources.h']:
    data = subprocess.check_output(['git', '-C', str(repo), 'show', sys.argv[3] + ':native/services/ui/' + name])
    (ui / name).write_bytes(data)
third_party = ui.parents[1] / 'third_party'
if not third_party.exists():
    third_party.symlink_to(repo / 'native/third_party', target_is_directory=True)
PY
    src=$out/baseline/native/services/ui
    test=$src/tests/vk_vsync_test.cpp
fi
python3 -I - "$src" "$out" <<'PY'
import pathlib, sys
src, out = map(pathlib.Path, sys.argv[1:])
vk = (src / 'vk.cpp').read_text()
faces = (src / 'faces.cpp').read_text()
def part(s, start, end):
    a = s.index(start)
    return s[a:s.index(end, a)]
def save(name, text):
    (out / (name + '_under_test.inc')).write_text(text)
save('faces_pipeline', part(faces, 'constexpr uint32_t kRingPipe', '// A batch'))
texture = (src / 'render_texture.cpp').read_text()
save('texture_sample', part(texture, 'bool shows(const Gpu* g) {', 'void destroy_staging(') + part(texture, 'bool texture_sample(', '\nvoid ready('))
save('vsync_types', part(vk, 'struct DeviceFns {', '\nstd::mutex g_mu;'))
save('vsync_resources', part(vk, 'void destroy_swap_resources(', '\nbool ensure_imgui_vulkan('))
save('vsync_backend', part(vk, 'bool ensure_imgui_vulkan(', '// Kiln\'s own lookup'))
save('vsync_draw', part(vk, 'bool draw(VkQueue', '// ---------------------------------------------------------------------------------------------------------------'))
save('vsync_hooks', part(vk, 'VkResult VKAPI_CALL hk_create_swapchain(', '// draw() under g_mu'))
save('vsync_present', part(vk, 'VkResult VKAPI_CALL hk_present(', '// Windows (Khronos loader)'))
save('vsync_dispatch', part(vk, 'PFN_vkVoidFunction swap_in(', '// LoadLibraryExW can return'))
save('vsync_upload', part(vk, 'VkResult VKAPI_CALL bounded_upload_wait(', '// ImGui\'s function loader:') if 'VkResult VKAPI_CALL bounded_upload_wait(' in vk else '')
save('vsync_loader', part(vk, 'PFN_vkVoidFunction imgui_loader(', '\nvoid destroy_swap_resources('))
save('vsync_result', part(vk, 'void present_result(', '\nVkResult VKAPI_CALL hk_present(') if 'void present_result(' in vk else '')
save('faces_buffer', part(faces, 'Buffer* buffer_locked(', '// Buffers whose faces'))
save('faces_record', part(faces, 'void record(VkCommandBuffer', '\nvoid after_present('))
PY
san=(-fsanitize=address,undefined -fno-sanitize-recover=undefined)
for f in imgui imgui_draw imgui_tables imgui_widgets; do
    g++ -std=c++20 -O1 -g "${san[@]}" -DNDEBUG -w -I"$imgui" -c "$imgui/$f.cpp" -o "$out/$f.o"
done
g++ -std=c++20 -O1 -g "${san[@]}" -DNDEBUG -DIMGUI_IMPL_VULKAN_NO_PROTOTYPES -DVK_NO_PROTOTYPES -pthread -Wall -Wextra -Wno-missing-field-initializers \
    -I"$out" -I"$here/../../../core/abi" -I"$imgui" -I"$imgui/vulkan-headers/include" "$test" \
    "$out/imgui.o" "$out/imgui_draw.o" "$out/imgui_tables.o" "$out/imgui_widgets.o" -o "$out/vk_vsync_test"
"$out/vk_vsync_test"
