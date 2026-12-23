#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Async multi-buffered ImGui texture upload tests: production vk.cpp + ImGui Vulkan backend over a strict fake driver.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/ui-vk-upload-test
mkdir -p "$out"
imgui=$here/../../../third_party/imgui
src=$here/..
python3 -I - "$src" "$out" <<'PY'
import pathlib, sys
src, out = map(pathlib.Path, sys.argv[1:])
vk = (src / 'vk.cpp').read_text()
def part(s, start, end):
    a = s.index(start)
    return s[a:s.index(end, a)]
def save(name, text):
    (out / (name + '_under_test.inc')).write_text(text)
save('upload_types', part(vk, 'struct DeviceFns {', '\nstd::mutex g_mu;'))
save('upload_wait', part(vk, 'VkResult VKAPI_CALL bounded_upload_wait(', '// ImGui\'s function loader:') if 'VkResult VKAPI_CALL bounded_upload_wait(' in vk else '')
save('upload_loader', part(vk, 'PFN_vkVoidFunction imgui_loader(', '\nvoid destroy_swap_resources('))
save('upload_resources', part(vk, 'void destroy_swap_resources(', '\nbool ensure_imgui_vulkan('))
save('upload_backend', part(vk, 'bool ensure_imgui_vulkan(', '// Kiln\'s own lookup'))
save('upload_draw', part(vk, 'bool draw(VkQueue', '// ---------------------------------------------------------------------------------------------------------------'))
save('upload_destroy_device', part(vk, 'void VKAPI_CALL hk_destroy_device(', '\nvoid remember_queue('))
save('upload_pre_overlay', part(vk, 'bool run_pre_overlay(', '\n// Detours'))
save('upload_hooks', part(vk, 'VkResult VKAPI_CALL hk_create_swapchain(', '// draw() under g_mu'))
save('upload_result', part(vk, 'void present_result(', '\nVkResult VKAPI_CALL hk_present('))
save('upload_present', part(vk, 'VkResult VKAPI_CALL hk_present(', '// Windows (Khronos loader)'))
save('upload_dispatch', part(vk, 'PFN_vkVoidFunction swap_in(', '// LoadLibraryExW can return'))
PY
san=(-fsanitize=address,undefined -fno-sanitize-recover=undefined)
for f in imgui imgui_draw imgui_tables imgui_widgets; do
    [[ $out/$f.o -nt $imgui/$f.cpp ]] || g++ -std=c++20 -O1 -g "${san[@]}" -w -I"$imgui" -c "$imgui/$f.cpp" -o "$out/$f.o"
done
g++ -std=c++20 -O1 -g "${san[@]}" -DIMGUI_IMPL_VULKAN_NO_PROTOTYPES -DVK_NO_PROTOTYPES -pthread -Wall -Wextra -Wno-missing-field-initializers \
    -I"$out" -I"$here/../../../core/abi" -I"$imgui" -I"$imgui/vulkan-headers/include" "$here/vk_upload_test.cpp" \
    "$out/imgui.o" "$out/imgui_draw.o" "$out/imgui_tables.o" "$out/imgui_widgets.o" -o "$out/vk_upload_test"
"$out/vk_upload_test"
