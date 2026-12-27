// SPDX-License-Identifier: MIT
// kiln.render's scene surfaces (0.2.0-dev.33.3; kiln_render.h "scene surfaces"): scene_surface.cpp (the records' glue, the
// overlay's draw, the GPU objects). The pure parts are scene_surface_core.h.
#pragma once
#ifndef VK_NO_PROTOTYPES
#define VK_NO_PROTOTYPES
#endif
#include <vulkan/vulkan.h>

#include <cstdint>

#include "faces.h"
#include "services/kiln_render.h"

namespace kui {
// render.cpp: the live, shown scene surfaces (the overlay draws frames for them, as for acquire_frames' handles).
void render_surface_demand(uint32_t surfaces);
}

namespace kui::scene {

// kiln.render's table (render.cpp), any thread.
KilnResult KILN_CALL create(KilnOwner owner, const KilnRenderSurface* surface, KilnHandle* out);
KilnResult KILN_CALL info(KilnHandle surface, KilnRenderSurfaceInfo* out);
KilnResult KILN_CALL release(KilnHandle surface);
KilnResult KILN_CALL clear(KilnOwner owner);
KilnResult KILN_CALL status(KilnRenderSurfaceStatus* out);
KilnResult KILN_CALL probe(KilnOwner owner, const KilnRenderSurface* area, KilnHandle* out);
KilnResult KILN_CALL probe_read(KilnOwner owner, KilnHandle handle, KilnRenderProbe* out);
bool probes_due();
bool record_probes(const kui::faces::Frame& f);
void probes_submitted(uint64_t serial, bool submitted);

void ready(const KilnApi* api, KilnOwner owner);  // on_ready: owner retirement, the client world, the rows

// ---- vk.cpp: the overlay's frame (present thread, its lock held) ----
bool due();  // a live, shown surface exists: the overlay plans one each frame
// Before vk.cpp reads whether an external image is sampled: the camera, the scene depth (faces.cpp surface_depth) and each
// surface's texture (render_texture.cpp surface_source marks its use in this frame). f.commands is not used. True: draws.
bool plan(const kui::faces::Frame& f);
// After the command buffer began, before the overlay's render pass: the pipeline, the barriers. True: there are draws.
bool prepare(const kui::faces::Frame& f);
bool samples_depth();  // the prepared frame reads the scene depth's copy (the submit waits at FRAGMENT_SHADER too)
void record(VkCommandBuffer cb, VkRenderPass pass, VkExtent2D extent);  // inside the overlay's render pass, first
void after_present();             // retired pipelines whose frames completed go; the rows when they changed
void device_gone(VkDevice device);  // vk.cpp hk_destroy_device (idle): every GPU object on it goes

}  // namespace kui::scene
