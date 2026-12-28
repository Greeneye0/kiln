#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.render's scene surfaces (scene_surface_core.h, 0.2.0-dev.33.3): the request checks, the records and their ends, the
# frame plan and its clip-space corners, what a frame did, the capability rows; and the wiring the overlay's frame
# depends on (vk.cpp's order, the shared depth test, the table). Host only, no game, GPU or Wine. World captures (Q8)
# are render_texture_test.sh and faces_depth_gate_test.sh; their sigdb pattern is scene_capture_sigdb_test.py.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/scene-test
mkdir -p "$out"
ui=$here/..
python3 -I - "$ui/vk.cpp" "$ui/faces.cpp" "$ui/render.cpp" "$ui/render_texture.cpp" "$ui/shaders/scene_surface.frag" \
    "$ui/shaders/scene_surface.vert" "$ui/shaders/faces.frag" "$ui/scene_surface.cpp" \
    "$here/../../../third_party/imgui/backends/imgui_impl_vulkan.cpp" <<'PY'
import pathlib, re, sys
vk, faces, render, rtex, frag, vert, faces_frag, glue, imgui = (pathlib.Path(p).read_text() for p in sys.argv[1:])
n = 0
def check(ok, what):
    global n
    assert ok, what
    n += 1
# the surfaces' textures are picked (their use marked) before the overlay reads whether an external image is sampled
check(vk.index('scene::plan(ff)') < vk.index('const bool external = g_ext.sampled();'), 'surfaces planned after the sampled check')
check(vk.index('scene::prepare(ff)') > vk.index('ff.commands = cb;'), 'surfaces prepared before the command buffer began')
check(vk.index('scene::record(cb') < vk.index('faces::record(cb') < vk.index('ImGui_ImplVulkan_RenderDrawData(dd, cb)'),
      'surfaces not drawn first in the pass')
check('external || faces_read_depth || surfaces_read_depth' in vk, 'the submit does not wait at the fragment stage for surfaces')
check('!captures && !faces_due && !surfaces' in vk and '!faces_drawn && !surfaces_drawn' in vk, 'a surfaces-only frame is dropped')
check(vk.count('scene::after_present();') == 2 and 'scene::device_gone(dev);' in vk, 'surfaces miss a present or device end')
check('g_overlay_listener[8]' in vk, 'the overlay listener table has no room for scene surfaces')
# the scene depth is faces' own pick of this frame
body = faces[faces.index('bool surface_depth('):faces.index('void record(VkCommandBuffer cb')]
check('follow_size_locked(g, f.presents)' in body and 'pick_locked(g, f.presents)' in body, 'surface_depth picks differently')
check('r.marker = f.serial' in body, 'surface_depth leaves retired depth images unmarked')
# the depth test is world faces' (same planes, bias, jittered 4x4 filter and sky rule); the push block matches on both stages
cov_fn = lambda s: s[s.index('vec4 cov4('):s.index('\nvoid main()')]
check(cov_fn(frag) == cov_fn(faces_frag), 'the surfaces depth test differs from world faces')
check('(n * fa) / (n + max(d, vec4(0.0)) * (fa - n))' in frag and 'greaterThan(d, vec4(0.0))' in frag, 'reverse-Z decode differs')
check('greaterThan(zt, zs + p.depth.z + p.depth.w * zt)' in frag, 'absolute or per-metre depth bias differs')
check('gl_FragCoord.xy * p.scale + jit' in frag and 'grad_inv_z / p.scale' in frag, 'jitter and gradient must use render texels')
check('fd.push.depth[2] = d.bias, fd.push.depth[3] = d.bias_rel' in glue and
      'kfaces::pack_jitter(sd.jitter_x, sd.jitter_y)' in glue, 'the picture must use its bias and the jitter of the depth copy')
main_body = frag[frag.index('void main()'):]
check('c.a *= 1.0 - scene_coverage(inv_z, grad_inv_z)' in main_body, 'scene coverage must attenuate alpha')
check(main_body.index('texture(sampler2D(tex, smp), v_uv)') < main_body.index('scene_coverage('), 'texture sampled after depth test')
block = lambda s: re.sub(r'//[^\n]*', '', s[s.index('uniform P {'):s.index('} p;')]).split()
check(block(frag) == block(vert), 'vertex and fragment push blocks differ')
check('static_assert(sizeof(Push) == 128' in glue, 'the push block is not 128 bytes')
check('(set = 0, binding = 0) uniform sampler2D scene' in frag, 'set 0 differs from faces draw_dsl')
for source, binding in [(faces, 'draw_b'), (glue, 'depth_b')]:
    check('VkDescriptorSetLayoutBinding ' + binding + '{0, VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, 1, VK_SHADER_STAGE_FRAGMENT_BIT, nullptr}' in source,
          'the depth set layout must match both pipelines')
dummy = glue[glue.index('bool make_dummy('):glue.index('Gpu* make_gpu(')]
check('ci.format = VK_FORMAT_R8G8B8A8_UNORM;' in dummy and 'vi.format = ci.format;' in dummy and
      'VK_IMAGE_USAGE_SAMPLED_BIT' in dummy and 'VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER' in dummy,
      'the stand-in bound with the linear picture sampler needs guaranteed linear filtering')
# set 1 binds the overlay's external texture sets (ImGui_ImplVulkan_AddTexture): it must be ImGui's own texture set layout,
# and the shader must read it as that descriptor type (a SAMPLED_IMAGE set read as a combined image sampler is undefined)
imgui_tex = re.search(r'CreateDescriptorSetLayout\(&bd->DescriptorSetLayoutTexture, (VK_DESCRIPTOR_TYPE_\w+)\)', imgui)
glue_tex = re.search(r'VkDescriptorSetLayoutBinding tex_b\{0, (VK_DESCRIPTOR_TYPE_\w+), 1, VK_SHADER_STAGE_FRAGMENT_BIT, nullptr\}', glue)
check(imgui_tex and glue_tex and glue_tex.group(1) == imgui_tex.group(1), "set 1 is not ImGui's texture set layout")
shader_tex = {'VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE': '(set = 1, binding = 0) uniform texture2D tex',
              'VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER': '(set = 1, binding = 0) uniform sampler2D tex'}
check(imgui_tex and shader_tex.get(imgui_tex.group(1), '?') in frag, 'scene_surface.frag reads set 1 as another descriptor type')
check('(set = 2, binding = 0) uniform sampler smp' in frag and 'sampler2D(tex, smp)' in frag,
      "the surfaces' sampler is not Kiln's own set 2")
# the table and the texture lookup
check('&kui::scene::create, &kui::scene::info, &kui::scene::release, &kui::scene::clear, &kui::scene::status' in render,
      'kiln.render table misses the surface members')
check('scene::probes_due()' in vk and 'probes && scene::record_probes(ff)' in vk, 'no demand-only depth read')
check('sd.jitter_x, sd.jitter_y, &copy.patch' in glue, 'probe rays must follow the selected depth copy')
check('!surfaces && !probes' in vk and '!surfaces_drawn && !probed' in vk and 'captured || probed' in vk,
      'read alone must submit and wait at TRANSFER')
swap = pathlib.Path(sys.argv[1]).with_name('upscale.cpp').read_text()
for hook in ('on_record_before', 'on_record_after', 'on_create_after'):
    body = swap.split('void ' + hook + '(', 1)[1].split('{', 1)[1].lstrip()
    check(body.startswith('if (stages::view_kind() == stages::Kind::secondary) return;'),
          hook + " must leave the player's FSR clock, inputs and setup alone in secondary views")
swap = swap[swap.index('void on_fsr_override('):]
check('stages::view_kind() == stages::Kind::secondary' in swap and
      swap.index('stages::view_kind() == stages::Kind::secondary') < swap.index('g_last_fsr_ms.store('),
      "a second view's upscaler pass must not reach the swap behind the player's")
check('sizeof(kTable) == 648' in render and
      render.index('&kui::scene::probe_read') < render.index('&kui::stages::watch') <
      render.index('&kui::mesh::submit') < render.index('&kui::mesh::read') < render.index('&kui::mesh::material') < render.index('&kui::rtex::texture_photo') <
      render.index('&kui::region::request') < render.index('&kui::region::read') < render.index('&kui::rtex::camera_photo') <
      render.index('&kui::outline_set_color') < render.index('&kui::outline_copy') < render.index('&kui::wview::query') <
      render.index('&kui::mesh::texture,') < render.index('&kui::mesh::texture_read') < render.index('&kui::work_time::read') <
      render.index('&kui::wview::view_set') < render.index('&kui::wview::view_read'),
      'kiln.render probe, stage, mesh, region, photo, outline, view room, picture, cost and second view tail')
check('VK_SAMPLER_MIPMAP_MODE_LINEAR' in glue and 'mip_sampler_set(' in glue,
      'the mip chain samplers are not linear with a real maxLod (1.0)')
src = rtex[rtex.index('bool surface_source('):]
check('g_core.find(texture)' in src and 'external_sample(ext, &tex_id)' in src, 'surface_source does not take the texture handle')
print(f'scene surface wiring: {n} checks passed')
PY
g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -I"$here/../../../core/abi" \
    -I"$here/../../../third_party/imgui/vulkan-headers/include" "$here/scene_surface_test.cpp" -o "$out/scene_surface_test"
"$out/scene_surface_test"
