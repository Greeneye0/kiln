// SPDX-License-Identifier: MIT
// Exercise the actual render service with host ImGui and OS/hook stand-ins, under ASan/UBSan.
#include <cassert>
#include <cmath>
#include <future>
#include <map>
#include <string>
#include <thread>
#include <limits>
#include <vector>
#include "game_functions/camera.g.h"
#include "../render.cpp"
#include "../scene_surface_core.h"
#include "../slider.h"

namespace kui {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
static thread_local bool drawing = false;
bool in_frame() { return drawing; }
KilnHandle next_handle() { static std::atomic<KilnHandle> h{1}; return h++; }
void logf(int, const char*, ...) {}
void vk_status(KilnUiStatus* out) { out->width = 1920; out->height = 1080; }
static std::atomic<uint64_t> g_test_presents{0};
uint64_t vk_presents() { return g_test_presents.load(std::memory_order_relaxed); }
static bool image_ready = false;  // an uploaded image (or a captured render texture) draws
bool image_texture(KilnHandle, ImTextureRef* out) {
    if (!image_ready) return false;
    *out = ImTextureRef(static_cast<ImTextureID>(0x77));
    return true;
}
static textstyle::Cache test_styles;
static uint32_t pushed_face = 0;
const textstyle::Style& style_text(uint32_t id) { return test_styles[id < textstyle::kStyleCount ? id : 0]; }
bool style_push_font(uint32_t face) { pushed_face = face; ImGui::PushFont(ImGui::GetIO().Fonts->Fonts[0], 0); return true; }
// outline.cpp is Windows glue (its logic is outline_core.h, tests/outline_test.cpp): stand-ins for kTable's v2 members
KilnResult KILN_CALL outline_add(KilnOwner, KilnEntity, const KilnRenderOutline*, KilnHandle*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL outline_info(KilnHandle, KilnRenderOutlineInfo*) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL outline_remove(KilnHandle) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL outline_clear(KilnOwner) { return KILN_OK; }
// the table serves them through the Gate's recording wrappers (gate_kind.cpp, lane G15): here straight through
KilnResult KILN_CALL gate_outline_add(KilnOwner o, KilnEntity e, const KilnRenderOutline* p, KilnHandle* h) { return outline_add(o, e, p, h); }
KilnResult KILN_CALL gate_outline_remove(KilnHandle h) { return outline_remove(h); }
KilnResult KILN_CALL gate_outline_clear(KilnOwner o) { return outline_clear(o); }
KilnResult KILN_CALL outline_status(KilnRenderOutlineStatus*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL outline_shape(KilnHandle, KilnRenderOutlineShape*, void*, uint32_t) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL outline_shape_status(KilnRenderShapeStatus*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL outline_set_color(KilnHandle, uint32_t, uint32_t) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL outline_color(KilnHandle, KilnRenderOutlineColor*) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL outline_colors(KilnRenderOutlineColors*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL outline_copy(KilnHandle, KilnRenderOutlineCopy*) { return KILN_ERR_NOT_FOUND; }
namespace wview { KilnResult KILN_CALL query(KilnRenderViews*) { return KILN_ERR_UNAVAILABLE; } }  // view_room.cpp is Windows glue
namespace wview {  // second_view.cpp (1.0): the same
KilnResult KILN_CALL view_set(KilnOwner, KilnHandle, const KilnRenderView*, KilnHandle*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL view_read(KilnOwner, KilnHandle, KilnRenderViewState*) { return KILN_ERR_UNAVAILABLE; }
void views_retire(KilnOwner) {}
}
// render_texture.cpp is Windows glue (its logic is render_texture_core.h, tests/render_texture_test.cpp): kTable's v6 members
namespace rtex {
KilnResult KILN_CALL texture_photo(KilnOwner, KilnHandle, const KilnRenderCapture*, KilnRenderPhoto*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL camera_photo(KilnOwner, KilnHandle, const KilnCameraPhotoRequest*, KilnCameraPhoto*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL create(KilnOwner, uint32_t, uint32_t, KilnHandle*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL capture(KilnHandle, const KilnRenderCapture*) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL info(KilnHandle, KilnRenderTextureInfo*) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL image(KilnHandle, KilnHandle*) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL read(KilnHandle, uint8_t*, size_t, size_t*) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL release(KilnHandle) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL clear(KilnOwner) { return KILN_OK; }
KilnResult KILN_CALL status(KilnRenderTextureStatus*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL set_pixels(KilnHandle, const void*, size_t, uint32_t) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL set_png(KilnHandle, const void*, size_t, uint32_t) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL reads(KilnHandle, KilnRenderTextureReads*) { return KILN_ERR_NOT_FOUND; }
}  // namespace rtex
// faces.cpp is Windows glue (its logic is faces_core.h, tests/faces_test.cpp): kTable's v7 members
namespace faces {
KilnResult KILN_CALL create(KilnOwner, const KilnRenderFaceBatch*, const KilnRenderFace*, uint32_t, KilnHandle*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL set(KilnHandle, const KilnRenderFace*, uint32_t) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL options(KilnHandle, const KilnRenderFaceBatch*) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL info(KilnHandle, KilnRenderFaceInfo*) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL release(KilnHandle) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL clear(KilnOwner) { return KILN_OK; }
KilnResult KILN_CALL status(KilnRenderFacesStatus*) { return KILN_ERR_UNAVAILABLE; }
}  // namespace faces
// gpu_frames.cpp is Windows glue (its logic is gpu_frames_core.h, tests/gpu_frames_test.cpp): kTable's v8 member
namespace gpu_frames {
KilnResult KILN_CALL query(KilnRenderGpuFrames*) { return KILN_ERR_UNAVAILABLE; }
}  // namespace gpu_frames
namespace region {
KilnResult KILN_CALL request(KilnOwner, KilnHandle, const KilnTerrainRequest*, KilnHandle*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL read(KilnOwner, KilnHandle, KilnTerrainSnapshot*, uint8_t*, size_t) { return KILN_ERR_NOT_FOUND; }
void retire(KilnOwner) {}
}
namespace mesh {
KilnResult KILN_CALL submit(KilnOwner, KilnHandle, const KilnRenderMesh*, KilnHandle*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL read(KilnOwner, KilnHandle, KilnRenderMeshState*) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL material(KilnOwner, KilnHandle, KilnRenderMaterial*) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL texture(KilnOwner, KilnHandle, KilnHandle, KilnRenderMeshTexture*) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL texture_read(KilnOwner, KilnHandle, KilnRenderMeshTexture*) { return KILN_ERR_NOT_FOUND; }
}
namespace work_time {
KilnResult KILN_CALL read(KilnHandle, KilnRenderWork*) { return KILN_ERR_UNAVAILABLE; }
}
namespace stages {
KilnResult KILN_CALL watch(KilnOwner, uint32_t, KilnHandle*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL read(KilnOwner, KilnHandle, KilnRenderStages*) { return KILN_ERR_NOT_FOUND; }
void retire(KilnOwner) {}
int ends;
void invalidate(uint32_t) { ++ends; }
}
// scene_surface.cpp is Windows glue (its logic is scene_surface_core.h, tests/scene_surface_test.cpp): the scene surfaces
namespace scene {
KilnResult KILN_CALL probe(KilnOwner, const KilnRenderSurface*, KilnHandle*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL probe_read(KilnOwner, KilnHandle, KilnRenderProbe*) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL create(KilnOwner, const KilnRenderSurface*, KilnHandle*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL info(KilnHandle, KilnRenderSurfaceInfo*) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL release(KilnHandle) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL clear(KilnOwner) { return KILN_OK; }
KilnResult KILN_CALL status(KilnRenderSurfaceStatus*) { return KILN_ERR_UNAVAILABLE; }
}  // namespace scene
namespace mglow {
KilnResult KILN_CALL set(KilnOwner, const KilnRenderGlow*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL clear(KilnOwner, KilnEntity) { return KILN_OK; }
KilnResult KILN_CALL clear_owner(KilnOwner) { return KILN_OK; }
KilnResult KILN_CALL status(KilnRenderGlowStatus*) { return KILN_ERR_UNAVAILABLE; }
}  // namespace mglow
namespace overlay {
KilnResult KILN_CALL image_create(KilnOwner, const void*, size_t, uint64_t*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL image_destroy(KilnOwner, uint64_t) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL set(KilnOwner, KilnEntity, const KilnRenderOverlayLayer*, uint32_t) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL clear_owner(KilnOwner) { return KILN_OK; }
KilnResult KILN_CALL status(KilnRenderOverlayStatus*) { return KILN_ERR_UNAVAILABLE; }
}  // namespace overlay
namespace mcolor {
KilnResult KILN_CALL set(KilnOwner, const KilnRenderModelColors*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL clear(KilnOwner, KilnEntity, uint32_t) { return KILN_OK; }
KilnResult KILN_CALL clear_owner(KilnOwner) { return KILN_OK; }
KilnResult KILN_CALL status(KilnRenderModelColorsStatus*) { return KILN_ERR_UNAVAILABLE; }
}  // namespace mcolor
}

int main() {
    // Unknown build: no hook is installed, screen APIs remain registered.
    KilnApi api{};
    api.feature = [](KilnStr) -> bool { return false; };
    kui::g_api = &api;
    assert(!kui::render_install());
    KilnRenderCamera camera{};
    camera.size = sizeof camera;
    assert(t_camera(&camera) == KILN_ERR_UNAVAILABLE && !camera.available && !camera.valid);
    assert(t_acquire(1, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    KilnHandle handle = 0;
    kui::g_overlay_mode = kui::OverlayMode::drawing_off;
    assert(t_acquire(1, &handle) == KILN_ERR_UNAVAILABLE && handle == 0 && kui::g_render_demand == 0);
    kui::g_overlay_mode = kui::OverlayMode::on;
    assert(t_acquire(1, &handle) == KILN_OK && kui::g_render_demand == 1);
    assert(t_release(handle) == KILN_OK && kui::g_render_demand == 0);
    assert(t_release(handle) == KILN_ERR_NOT_FOUND);
    // shown scene surfaces keep the overlay drawing as a holder does, and the two counts add up
    kui::render_surface_demand(2);
    assert(kui::g_render_demand == 2);
    assert(t_acquire(1, &handle) == KILN_OK && kui::g_render_demand == 3);
    assert(t_release(handle) == KILN_OK && kui::g_render_demand == 2);
    kui::render_surface_demand(0);
    assert(kui::g_render_demand == 0);

    // Copy and metadata stay coherent while a main-thread writer and multiple readers contend.
    g_cam_on = true;
    std::atomic<bool> done{false};
    std::thread writer([&] {
        for (int i = 1; i <= 20000; ++i) {
            std::lock_guard lk(g_cam_mu);
            g_cam.pos[0] = i; g_cam.pos[1] = i * 2; g_cam.pos[2] = i * 3;
            g_cam_frames = i;
            g_cam_ms = GetTickCount64();
        }
        done = true;
    });
    auto reader = [&] {
        do {
            CamData d{}; uint64_t frame = 0, age = 0;
            if (snapshot(&d, &frame, &age)) {
                assert(d.pos[0] == static_cast<int64_t>(frame));
                assert(d.pos[1] == d.pos[0] * 2 && d.pos[2] == d.pos[0] * 3);
                assert(age < 60000);  // no unsigned underflow
            }
        } while (!done);
    };
    std::thread r1(reader), r2(reader);
    writer.join(); r1.join(); r2.join();
    // A contended read returns immediately instead of stalling the render thread.
    std::unique_lock held(g_cam_mu);
    auto read = std::async(std::launch::async, [] {
        CamData d{}; uint64_t f, a; return snapshot(&d, &f, &a);
    });
    assert(read.wait_for(std::chrono::seconds(2)) == std::future_status::ready);
    assert(!read.get());
    held.unlock();

    ImGui::CreateContext();
    auto& io = ImGui::GetIO();
    io.IniFilename = nullptr;
    io.DisplaySize = ImVec2(1920, 1080);
    io.Fonts->AddFontDefault();
    io.Fonts->Build();
    ImGui::NewFrame();
    const float inf = std::numeric_limits<float>::infinity();
    const float nan = std::numeric_limits<float>::quiet_NaN();
    t_line(0, 0, 10, 10, ~0u, 1);  // out of callback: no-op
    assert(kTable.header.size == 648 && kTable.header.version == 9 && kTable.text_styled && kTable.outline_shape &&
           kTable.outline_shape_status && kTable.image_quad && kTable.texture_status && kTable.faces_create &&
           kTable.faces_status && kTable.gpu_frames == &kui::gpu_frames::query && kTable.surface_create == &kui::scene::create &&
           kTable.surface_info == &kui::scene::info && kTable.surface_release == &kui::scene::release &&
           kTable.surface_clear == &kui::scene::clear && kTable.surface_status == &kui::scene::status &&
           kTable.glow_set == &kui::mglow::set && kTable.glow_clear == &kui::mglow::clear &&
           kTable.glow_clear_owner == &kui::mglow::clear_owner && kTable.glow_status == &kui::mglow::status &&
           kTable.overlay_image_create == &kui::overlay::image_create && kTable.overlay_image_destroy == &kui::overlay::image_destroy &&
           kTable.overlay_set == &kui::overlay::set && kTable.overlay_clear_owner == &kui::overlay::clear_owner &&
           kTable.overlay_status == &kui::overlay::status &&
           kTable.model_colors_set == &kui::mcolor::set && kTable.model_colors_clear == &kui::mcolor::clear &&
           kTable.model_colors_clear_owner == &kui::mcolor::clear_owner && kTable.model_colors_status == &kui::mcolor::status &&
           kTable.texture_set_pixels == &kui::rtex::set_pixels && kTable.texture_set_png == &kui::rtex::set_png &&
           kTable.texture_reads == &kui::rtex::reads && kTable.surface_probe == &kui::scene::probe &&
           kTable.surface_probe_read == &kui::scene::probe_read && kTable.stages_watch == &kui::stages::watch &&
           kTable.stages_read == &kui::stages::read && kTable.mesh_draw == &kui::mesh::submit && kTable.mesh_read == &kui::mesh::read &&
           kTable.mesh_material == &kui::mesh::material && kTable.mesh_texture == &kui::mesh::texture &&
           kTable.mesh_texture_read == &kui::mesh::texture_read && kTable.work_read == &kui::work_time::read && kTable.texture_photo == &kui::rtex::texture_photo &&
           kTable.terrain_watch == &kui::region::request && kTable.terrain_read == &kui::region::read &&
           kTable.camera_photo == &kui::rtex::camera_photo && kTable.outline_set_color == &kui::outline_set_color &&
           kTable.outline_color == &kui::outline_color && kTable.outline_colors == &kui::outline_colors &&
           kTable.outline_copy == &kui::outline_copy && kTable.view_room == &kui::wview::query && kTable.view_set == &kui::wview::view_set && kTable.view_read == &kui::wview::view_read);
    const float quad[8] = {0, 0, 10, 0, 12, 10, -2, 10}, quad_uv[8] = {0, 0, 1, 0, 1, 1, 0, 1};
    kui::image_ready = true;
    t_image_quad(1, quad, quad_uv, ~0u);  // out of callback: no-op
    assert(kTable.text_styled(1, 100, 200, "hi", 0, 0) == KILN_ERR_WRONG_THREAD);
    kui::drawing = true;
    auto* d = ImGui::GetBackgroundDrawList();
    const int before = d->VtxBuffer.Size;
    t_line(0, 0, 10, 10, ~0u, inf);
    t_rect(0, 0, 10, 10, ~0u, nan, 1, 1);
    t_circle(10, 10, 4, ~0u, 0, inf, 0);
    t_triangle(0, 0, 10, 0, 5, 10, ~0u, inf, 0);
    float pts[] = {0, 0, 5, 5, 10, 0};
    t_polyline(pts, 3, ~0u, nan, 0, 0);
    // v6's image_quad: NULL corners, a non-finite one, an image not uploaded: nothing; else one quad of four vertices
    const float bad[8] = {0, 0, nan, 0, 12, 10, -2, 10};
    t_image_quad(1, nullptr, quad_uv, ~0u);
    t_image_quad(1, bad, quad_uv, ~0u);
    kui::image_ready = false;
    t_image_quad(1, quad, quad_uv, ~0u);
    assert(d->VtxBuffer.Size == before);
    kui::image_ready = true;
    t_image_quad(1, quad, quad_uv, ~0u);
    assert(d->VtxBuffer.Size == before + 4 && d->VtxBuffer[before + 2].pos.x == 12 && d->VtxBuffer[before + 2].uv.y == 1);
    const int after_quad = d->VtxBuffer.Size;
    kui::image_ready = false;
    t_polyline(pts, 3, ~0u, 2, 1, 0);
    t_text(10, 10, ~0u, 16, KILN_RENDER_TEXT_OUTLINE, {"hello", 5});
    assert(d->VtxBuffer.Size > after_quad);
    for (const auto& v : d->VtxBuffer) assert(std::isfinite(v.pos.x) && std::isfinite(v.pos.y));
    // NONE, unknown and unreadable styles must be the existing plain white text call, ignoring every flag.
    auto vertices = [&] (auto draw) {
        const int start = d->VtxBuffer.Size;
        draw();
        return std::vector<ImDrawVert>(d->VtxBuffer.Data + start, d->VtxBuffer.Data + d->VtxBuffer.Size);
    };
    auto same_vertices = [](const auto& a, const auto& b) {
        assert(a.size() == b.size());
        for (size_t i = 0; i < a.size(); ++i) {
            assert(a[i].pos.x == b[i].pos.x && a[i].pos.y == b[i].pos.y && a[i].col == b[i].col);
        }
    };
    auto plain = vertices([&] { t_text(100, 200, 0xffffffffu, 20, 0, {"ab", 2}); });
    for (uint32_t id : {0u, 1u, 9u, UINT32_MAX}) {
        auto fallback = vertices([&] { assert(kTable.text_styled(id, 100, 200, "ab", 20, 31) == KILN_OK); });
        same_vertices(plain, fallback);
    }
    auto& style = kui::test_styles[1];
    style.available = true; style.size_units = 24; style.bold = true; style.uppercase = true; style.spacing = 0.1f;
    style.fill = 0x123456ffu; style.shadow = true; style.shadow_color = 0x224466ffu;
    style.shadow_x = 2; style.shadow_y = 3; style.outline = true; style.outline_color = 0x667788ffu;
    ImFont* font = ImGui::GetFont();
    // styles are sized by the em, as the game sizes text: the style's units times the font's height in ems (font_metrics.h)
    const float em = kui::font_em(font);
    auto styled = vertices([&] { assert(kTable.text_styled(1, 100, 200, "ab", 0, KILN_RENDER_TEXT_CENTER_X) == KILN_OK); });
    assert(kui::pushed_face == KILN_UI_FONT_GAME_BOLD && ImGui::GetFont() == font); // push/pop balanced
    assert(styled.size() == 80); // two glyphs, ten complete passes, four vertices per glyph
    assert(styled[0].col == col(style.shadow_color) && styled[8].col == col(style.outline_color) && styled[72].col == col(style.fill));
    kui::textstyle::Input styled_in{100, 200, 0, 1920, 1080, ImGui::GetFontSize(), KILN_RENDER_TEXT_CENTER_X};
    styled_in.unit_pixels = em;  // 1 pixel per unit at 1920x1080, times the em
    const auto plan = kui::textstyle::build(1, style, styled_in, "ab",
        [&](uint32_t, float pixels, const char* text, size_t n) { return font->CalcTextSizeA(pixels, FLT_MAX, 0, text, text + n).x; });
    auto expected = vertices([&] {
        for (size_t i = 0; i < plan.count; ++i) for (const auto& g : plan.glyphs) {
            const auto& pass = plan.passes[i];
            d->AddText(font, plan.pixels, ImVec2(pass.x + g.x, pass.y + g.y), col(pass.color), plan.text.data() + g.at, plan.text.data() + g.at + g.bytes);
        }
    });
    same_vertices(styled, expected);
    const auto decorated = vertices([&] { assert(kTable.text_styled(1, 100, 200, "ab", 0, KILN_RENDER_TEXT_CENTER_X | 3) == KILN_OK); });
    same_vertices(styled, decorated); // SHADOW/OUTLINE flags cannot change a style
    ImGui::PushFont(font, 48); // a Kiln/player/window font scale must not scale style UI units again
    const auto scaled = vertices([&] { assert(kTable.text_styled(1, 100, 200, "ab", 0, KILN_RENDER_TEXT_CENTER_X) == KILN_OK); });
    same_vertices(styled, scaled);
    ImGui::PopFont();
    style.bold = false;
    assert(kTable.text_styled(1, 100, 200, "ab", 0, 0) == KILN_OK && kui::pushed_face == KILN_UI_FONT_GAME);
    assert(kTable.text_styled(1, nan, 0, "ab", 0, 0) == KILN_ERR_INVALID_ARGUMENT);
    assert(kTable.text_styled(1, 0, 0, nullptr, 0, 0) == KILN_ERR_INVALID_ARGUMENT);
    assert(kTable.text_styled(1, 0, 0, "ab", inf, 0) == KILN_ERR_INVALID_ARGUMENT);
    const int empty_before = d->VtxBuffer.Size;
    assert(kTable.text_styled(1, 0, 0, "", 0, 0) == KILN_OK && d->VtxBuffer.Size == empty_before);
    // Positive UI sizes are not restricted to ImGui's rasterizer sizes: keep the requested geometry even below
    // half a pixel (ImGui rounds that bake to zero) or above a practical atlas size (do not bake a giant glyph).
    style.uppercase = false; style.spacing = 0; style.outline = false; style.shadow = false;
    for (const float pixels : {0.125f, 65536.0f}) {
        const auto extreme = vertices([&] { assert(kTable.text_styled(1, 100, 200, "A", pixels, 0) == KILN_OK); });
        assert(extreme.size() == 4);
        auto* baked = font->GetFontBaked(std::clamp(pixels * em, 1.0f, 512.0f));
        const auto* glyph = baked->FindGlyph('A');
        const float scale = pixels * em / baked->Size;
        assert(extreme[0].pos.x == 100 + glyph->X0 * scale && extreme[0].pos.y == 200 + glyph->Y0 * scale);
        assert(extreme[2].pos.x == 100 + glyph->X1 * scale && extreme[2].pos.y == 200 + glyph->Y1 * scale);
        for (const auto& v : extreme) assert(std::isfinite(v.pos.x) && std::isfinite(v.pos.y));
        assert(ImGui::GetFont() == font);
    }
    std::puts("render_styled_host: fallback, passes, face, tracking, flags, refusals and 2 extreme sizes passed");
    kui::drawing = false;
    ImGui::Render();

    // Real mouse input must select values inside a tiny float range. ImGui's default %.3f rounds this to 0.
    constexpr float tiny_min = 1e-5f, tiny_max = 2e-5f;
    float tiny = tiny_min;
    ImVec2 tiny_start{}, tiny_end{};
    io.ConfigInputTrickleEventQueue = false;
    auto slider_frame = [&](ImVec2 mouse, bool down) {
        io.AddMousePosEvent(mouse.x, mouse.y);
        io.AddMouseButtonEvent(0, down);
        ImGui::NewFrame();
        ImGui::SetNextWindowPos(ImVec2(20, 20));
        ImGui::SetNextWindowSize(ImVec2(400, 100));
        ImGui::Begin("slider input test", nullptr, ImGuiWindowFlags_NoTitleBar | ImGuiWindowFlags_NoResize | ImGuiWindowFlags_NoMove | ImGuiWindowFlags_NoSavedSettings);
        ImGui::SetNextItemWidth(240);
        const bool changed = kui::slider_float("##tiny", &tiny, tiny_min, tiny_max);
        tiny_start = ImGui::GetItemRectMin();
        tiny_end = ImGui::GetItemRectMax();
        ImGui::End();
        ImGui::Render();
        return changed;
    };
    slider_frame(ImVec2(-100, -100), false);
    const ImVec2 middle((tiny_start.x + tiny_end.x) * 0.5f, (tiny_start.y + tiny_end.y) * 0.5f);
    slider_frame(middle, false); // hover the actual widget before pressing
    assert(slider_frame(middle, true));
    assert(std::isfinite(tiny) && tiny > tiny_min && tiny < tiny_max);
    const float midpoint = tiny;
    const ImVec2 three_quarters(tiny_start.x + (tiny_end.x - tiny_start.x) * 0.75f, middle.y);
    assert(slider_frame(three_quarters, true));
    assert(std::isfinite(tiny) && tiny > midpoint && tiny < tiny_max);
    const float selected = tiny;
    slider_frame(three_quarters, false);
    assert(tiny == selected);
    std::printf("float_slider: actual mouse selected %.9g in [%.9g, %.9g], release kept it\n", tiny, tiny_min, tiny_max);
    ImGui::DestroyContext();

    // Also exercise an unlocked, dynamic atlas, as the real Vulkan backend uses. A huge draw must not rasterize at
    // the requested huge size; the locked legacy atlas above would conceal that by choosing its existing bake.
    ImGui::CreateContext();
    auto& dynamic_io = ImGui::GetIO();
    dynamic_io.IniFilename = nullptr;
    dynamic_io.DisplaySize = ImVec2(1920, 1080);
    dynamic_io.BackendFlags |= ImGuiBackendFlags_RendererHasTextures;
    dynamic_io.Fonts->AddFontDefaultVector();
    ImGui::NewFrame();
    kui::drawing = true;
    auto* dynamic_font = ImGui::GetFont();
    auto* dynamic_draw = ImGui::GetBackgroundDrawList();
    for (const float pixels : {0.125f, 65536.0f}) {
        const int start = dynamic_draw->VtxBuffer.Size;
        assert(kTable.text_styled(1, 100, 200, "A", pixels, 0) == KILN_OK);
        assert(dynamic_draw->VtxBuffer.Size == start + 4);
        assert(dynamic_font->LastBaked->Size >= 1 && dynamic_font->LastBaked->Size <= 512);
        assert(ImGui::GetFont() == dynamic_font);
    }
    for (const auto& v : dynamic_draw->VtxBuffer) assert(std::isfinite(v.pos.x) && std::isfinite(v.pos.y));
    kui::drawing = false;
    ImGui::Render();
    ImGui::DestroyContext();
    std::puts("render_styled_sizes: 4 locked/dynamic atlas cases passed");

    // A snapshot cannot call a canceled callback, and unsubscribe waits for an in-flight call.
    auto state = std::make_shared<kui::CallbackLifetime>();
    std::promise<void> entered, finish;
    auto release = finish.get_future();
    std::thread callback([&] {
        std::lock_guard call(state->gate);
        assert(state->active);
        entered.set_value();
        release.wait();
    });
    entered.get_future().wait();
    assert(!state->drain(true).owns_lock()); // cross-callback cancellation must not block
    auto unsubscribe = std::async(std::launch::async, [&] {
        state->active.store(false, std::memory_order_release);
        auto drained = state->drain();
        assert(drained.owns_lock());
    });
    assert(unsubscribe.wait_for(std::chrono::milliseconds(10)) == std::future_status::timeout);
    finish.set_value();
    callback.join(); unsubscribe.get();
    {
        std::lock_guard call(state->gate);
        kui::CallbackLifetime::Invocation outer(state.get());
        assert(!state->active);
        assert(state->drain(true).owns_lock()); // self-unsubscribe is reentrant
        kui::CallbackLifetime other;
        kui::CallbackLifetime::Invocation inner(&other);
        assert(!state->drain(true).owns_lock()); // the outer call is still on this thread's stack
        assert(other.drain(true).owns_lock());
        kui::CallbackLifetime idle;
        assert(idle.drain(true).owns_lock()); // another idle subscription can still drain
        kui::CallbackLifetime::Invocation recursive(state.get());
        assert(!state->drain(true).owns_lock()); // self-unsubscribe also cannot drain an earlier recursive invocation
    }
    std::puts("render_host: base checks passed");

    // ---- Bug A: moving/turning camera + rendered FOV alignment against scene surfaces ----
    // Replays the client's frame sequence (0x914bf0): input writer before client world update (previous frame's pose,
    // constant input FOV), then update + scene render at the new pose & rendered FOV, then VisualFrameReady while
    // vk_presents() == f - 1, then hk_present increments vk_presents() to f and the overlay plans surfaces / reads
    // camera / projects world_to_screen. Red on 33.35 (input camera is 1 frame behind + wrong FOV).
    {
        struct TapSub {
            uint32_t func_id = 0, tap_index = 0;
            KilnGameTapFn fn = nullptr;
            void* user = nullptr;
            KilnGameFuncDestroyFn destroy_user = nullptr;
            bool active = false;
        };
        static std::vector<TapSub> taps;
        static KilnWorldEventFn world_cb = nullptr;
        static void* world_user = nullptr;
        static bool visual_feature = true;
        taps.clear();
        world_cb = nullptr;
        world_user = nullptr;
        visual_feature = true;

        static KilnGateFunctionsApi gf{};
        gf.header = {sizeof gf, KILN_GATE_FUNCTIONS_VERSION};
        gf.tap_state = [](uint32_t id, uint32_t idx) -> uint32_t {
            if (id == kiln::gate::functions::client::inputWriter::kStableId &&
                idx == kiln::gate::functions::client::inputWriter::tap_cameraWritten::kTapIndex)
                return KILN_GF_STATE_RESOLVED;
            if (visual_feature && id == kiln::gate::functions::camera::visualFrameReady::kStableId &&
                idx == kiln::gate::functions::camera::visualFrameReady::tap_frameReady::kTapIndex)
                return KILN_GF_STATE_RESOLVED;
            return KILN_GF_STATE_UNRESOLVED;
        };
        gf.subscribe_tap = [](KilnOwner, const KilnGameFuncTapDesc* desc, KilnGameTapFn fn, void* user, KilnHandle* out) -> KilnResult {
            if (!desc || !fn || !out) return KILN_ERR_INVALID_ARGUMENT;
            taps.push_back({desc->func_id, desc->tap_index, fn, user, desc->destroy_user, true});
            *out = taps.size();
            return KILN_OK;
        };
        gf.unsubscribe = [](KilnHandle h) -> KilnResult {
            if (h == 0 || h > taps.size()) return KILN_ERR_NOT_FOUND;
            auto& s = taps[h - 1];
            if (s.active) {
                s.active = false;
                if (s.destroy_user) s.destroy_user(s.user);
            }
            return KILN_OK;
        };

        auto fire_tap = [&](uint32_t id, uint32_t idx, KilnRegisters& regs) {
            for (const TapSub& s : taps)
                if (s.active && s.func_id == id && s.tap_index == idx) s.fn(&regs, 0, s.user);
        };

        static const std::map<std::string, int64_t> kCsts = {
            {"render/client.cam.obj", 0x20},
            {"render/client.cpi.camera", 0x20},
            {"render/client.cpi.rotation", 0x38},
            {"render/client.cpi.distance", 0x48},
            {"render/client.cpi.fov_y", 0x4c},
            {"render/client.cpi.aspect", 0x50},
            {"render/client.cpi.near", 0x54},
            {"render/client.cpi.far", 0x58},
            {"camera/render.client_world", 0x20},
            {"camera/render.pose_start", 0x80},
            {"camera/render.pose_block1", 0x90},
            {"camera/render.pose_block2", 0xa0},
            {"camera/render.pose_tail", 0xb0},
            {"camera/render.near", 0xb8},
            {"camera/render.far", 0xbc},
            {"camera/render.selected_fov", 0xc0},
            {"camera/render.proj_aspect", 0x100},
            {"camera/render.proj_near", 0x104},
            {"camera/render.proj_far", 0x108},
            {"camera/render.proj_fov", 0x10c},
        };

        KilnApi full_api{};
        full_api.size = sizeof full_api;
        full_api.feature = [](KilnStr name) -> bool {
            const std::string s(name.ptr ? name.ptr : "", name.len);
            if (s == "render.camera") return true;
            if (s == "camera.rendered_snapshot") return visual_feature;
            return false;
        };
        full_api.constant = [](KilnStr name, int64_t* out) -> KilnResult {
            const std::string s(name.ptr ? name.ptr : "", name.len);
            auto it = kCsts.find(s);
            if (it == kCsts.end()) return KILN_ERR_NOT_FOUND;
            *out = it->second;
            return KILN_OK;
        };
        full_api.service = [](KilnStr name, uint32_t) -> const void* {
            const std::string s(name.ptr ? name.ptr : "", name.len);
            return s == KILN_GATE_FUNCTIONS_SERVICE ? static_cast<const void*>(&gf) : nullptr;
        };
        full_api.subscribe_world = [](KilnOwner, KilnWorldEventFn fn, void* user, KilnHandle* out) -> KilnResult {
            world_cb = fn;
            world_user = user;
            if (out) *out = 100;
            return KILN_OK;
        };

        // Reset camera globals before testing render_install() with full hooks.
        {
            std::lock_guard lk(g_cam_mu);
            g_cam = CamData{};
            g_cam_frames.store(0);
            g_cam_ms.store(0);
        }
        g_cam_on.store(false);
        kiln::gate::functions::bind(&gf);
        kui::g_api = &full_api;
        kui::g_test_presents.store(0);
        assert(kui::render_install());
        assert(g_cam_on.load() && g_visual_on.load());

        constexpr uint64_t kLiveWorld = 0x1122334455667788ull;
        constexpr uint64_t kOtherWorld = 0x99aabbccddeeff00ull;
        if (world_cb) {
            KilnWorldEvent ev{};
            ev.size = sizeof ev;
            ev.event = KILN_WORLD_STARTED;
            ev.kind = KILN_WORLD_CLIENT;
            ev.session = 1;
            ev.world = kLiveWorld;
            const int before = kui::stages::ends;
            world_cb(&ev, world_user);
            assert(kui::stages::ends == before);  // a mod's world-start handler may have run first and made its models
        }

        alignas(8) uint8_t fake_game[0x40] = {};
        void* cam_obj_ptr = reinterpret_cast<void*>(0x1);
        std::memcpy(fake_game + 0x20, &cam_obj_ptr, sizeof cam_obj_ptr);
        alignas(8) uint8_t fake_cpi[0x80] = {};
        alignas(8) uint8_t fake_renderer[0x180] = {};

        auto write_input = [&](double x, double y, double z, float yaw, float dist, float fov_in) {
            const int64_t pos[3] = {static_cast<int64_t>(std::llround(x * 4294967296.0)),
                                    static_cast<int64_t>(std::llround(y * 4294967296.0)),
                                    static_cast<int64_t>(std::llround(z * 4294967296.0))};
            const float rot[4] = {0.0f, std::sin(yaw * 0.5f), 0.0f, std::cos(yaw * 0.5f)};
            const float aspect = 16.0f / 9.0f, near_p = 0.1f, far_p = 100.0f;
            std::memcpy(fake_cpi + 0x20, pos, sizeof pos);
            std::memcpy(fake_cpi + 0x38, rot, sizeof rot);
            std::memcpy(fake_cpi + 0x48, &dist, 4);
            std::memcpy(fake_cpi + 0x4c, &fov_in, 4);
            std::memcpy(fake_cpi + 0x50, &aspect, 4);
            std::memcpy(fake_cpi + 0x54, &near_p, 4);
            std::memcpy(fake_cpi + 0x58, &far_p, 4);
            KilnRegisters regs{};
            regs.rbp = reinterpret_cast<uint64_t>(fake_game);
            regs.r14 = reinterpret_cast<uint64_t>(fake_cpi);
            fire_tap(kiln::gate::functions::client::inputWriter::kStableId,
                     kiln::gate::functions::client::inputWriter::tap_cameraWritten::kTapIndex, regs);
        };

        auto write_visual = [&](uint64_t world, double x, double y, double z, float yaw, float fov_rad, float aspect,
                                float near_p, float far_p, float sx = 1.0f) {
            const int64_t pos[3] = {static_cast<int64_t>(std::llround(x * 4294967296.0)),
                                    static_cast<int64_t>(std::llround(y * 4294967296.0)),
                                    static_cast<int64_t>(std::llround(z * 4294967296.0))};
            const float rot[4] = {0.0f, std::sin(yaw * 0.5f), 0.0f, std::cos(yaw * 0.5f)};
            const float scale[3] = {sx, 1.0f, 1.0f};
            std::memcpy(fake_renderer + 0x20, &world, 8);
            std::memcpy(fake_renderer + 0x80, pos, sizeof pos);
            std::memcpy(fake_renderer + 0x98, rot, sizeof rot);
            std::memcpy(fake_renderer + 0xa8, scale, sizeof scale);
            std::memcpy(fake_renderer + 0xb8, &near_p, 4);
            std::memcpy(fake_renderer + 0xbc, &far_p, 4);
            std::memcpy(fake_renderer + 0xc0, &fov_rad, 4);
            std::memcpy(fake_renderer + 0x100, &aspect, 4);
            std::memcpy(fake_renderer + 0x104, &near_p, 4);
            std::memcpy(fake_renderer + 0x108, &far_p, 4);
            std::memcpy(fake_renderer + 0x10c, &fov_rad, 4);
            KilnRegisters regs{};
            regs.rsi = reinterpret_cast<uint64_t>(fake_renderer);
            fire_tap(kiln::gate::functions::camera::visualFrameReady::kStableId,
                     kiln::gate::functions::camera::visualFrameReady::tap_frameReady::kTapIndex, regs);
        };

        // First: before ANY VisualFrameReady, present 1 must NOT match uninitialized visual stamp 0 (falls back to input).
        write_input(1.0, 0.0, 0.0, 0.0f, 4.5f, 1.13446f);
        kui::g_test_presents.store(1);
        {
            krender::Camera cam{};
            assert(kui::render_camera(&cam));
            assert(std::fabs(cam.pos[0] - 1.0) < 1e-6);
        }

        // Now simulate a 2x2 m picture on a wall at z = 6 m while moving sideways (0.083 m/frame = 5 m/s @ 60 fps)
        // and turning right (1.5 deg/frame = 90 deg/s @ 60 fps) with aiming FOV 0.85 rad (input FOV stays 1.13446 rad).
        constexpr float kW = 3840.0f, kH = 2160.0f;
        constexpr float kInputFov = 1.13446f, kRenderFov = 0.85f, kDist = 4.5f;
        ksurf::Desc surf{};
        surf.center[0] = 0.5;
        surf.center[1] = 0.2;
        surf.center[2] = 6.0;
        surf.width = 2.0f;
        surf.height = 2.0f;
        surf.texture = 1;

        // Also test pure motion with matching FOV (1.13446 rad == input FOV): isolates 1-frame pose lag from FOV.
        for (int f = 1; f <= 4; ++f) {
            const float render_fov = (f <= 2) ? kInputFov : kRenderFov;
            const double prev_x = 0.083 * (f - 1), cur_x = 0.083 * f;
            const float prev_yaw = 0.0261799f * (f - 1), cur_yaw = 0.0261799f * f;  // 1.5 deg/frame
            // 1. Input writer runs BEFORE client update: holds previous frame's pose and constant input FOV.
            write_input(prev_x, 0.0, 0.0, prev_yaw, kDist, kInputFov);
            // 2. Client update moves camera to (cur_x, cur_yaw, render_fov); scene renders and VisualFrameReady fires
            //    while vk_presents() is still the previous present count (f).
            write_visual(kLiveWorld, cur_x, 0.0, 0.0, cur_yaw, render_fov, kW / kH, 0.1f, 2000.0f);
            // A non-live-world renderer (e.g. preview) firing VisualFrameReady must not clobber the live world's pose.
            write_visual(kOtherWorld, 999.0, 999.0, 999.0, 1.0f, 1.2f, 1.0f, 0.5f, 50.0f);
            // 3. hk_present increments vk_presents() to f + 1, then overlay draws surfaces / faces / RenderFrameEvent.
            kui::g_test_presents.store(static_cast<uint64_t>(f + 1));

            krender::Camera drawn_cam{};
            assert(kui::render_camera(&drawn_cam));
            ksurf::FrameIn drawn_in{true, drawn_cam, kW, kH, true};
            float surf_clip[4][4]{};
            assert(ksurf::project(surf, drawn_in, surf_clip));

            // Where the game's scene actually rendered the same 4 world corners in frame f:
            krender::Camera scene_cam{{cur_x, 0.0, 0.0},
                                      {0.0f, std::sin(cur_yaw * 0.5f), 0.0f, std::cos(cur_yaw * 0.5f)},
                                      render_fov,
                                      0.1f};
            ksurf::FrameIn scene_in{true, scene_cam, kW, kH, true};
            float scene_clip[4][4]{};
            assert(ksurf::project(surf, scene_in, scene_clip));

            double max_px = 0.0;
            for (int c = 0; c < 4; ++c) {
                const double sx_s = (surf_clip[c][0] / surf_clip[c][3] * 0.5 + 0.5) * kW;
                const double sy_s = (surf_clip[c][1] / surf_clip[c][3] * 0.5 + 0.5) * kH;
                const double sx_g = (scene_clip[c][0] / scene_clip[c][3] * 0.5 + 0.5) * kW;
                const double sy_g = (scene_clip[c][1] / scene_clip[c][3] * 0.5 + 0.5) * kH;
                max_px = std::max(max_px, std::hypot(sx_s - sx_g, sy_s - sy_g));
            }
            std::printf("frame %d (fov %.3f) surface-vs-scene max corner drift: %.3f px\n", f, render_fov, max_px);
            std::fflush(stdout);
            assert(g_visual_frames.load() == static_cast<uint64_t>(f));
            assert(max_px < 0.05);

            // t_camera and t_world_to_screen must agree with the rendered frame too, keeping distance from input.
            KilnRenderCamera rc{};
            rc.size = sizeof rc;
            assert(t_camera(&rc) == KILN_OK && rc.valid == 1);
            assert(std::fabs(rc.position[0] - cur_x) < 1e-5);
            assert(std::fabs(rc.fov_y - render_fov) < 1e-5f);
            assert(std::fabs(rc.far_plane - 2000.0f) < 1e-3f);
            assert(std::fabs(rc.distance - kDist) < 1e-5f);
            float w2s[3]{};
            assert(t_world_to_screen(surf.center, kW, kH, w2s));
            float expected_w2s[3]{};
            assert(krender::project(scene_cam, surf.center, kW, kH, expected_w2s));
            assert(std::hypot(w2s[0] - expected_w2s[0], w2s[1] - expected_w2s[1]) < 0.05);
        }

        // Stamp mismatch (e.g. extra present without a new VisualFrameReady): falls back to the input camera.
        write_input(10.0, 0.0, 0.0, 0.0f, 3.0f, kInputFov);
        kui::g_test_presents.store(100);
        {
            krender::Camera cam{};
            assert(kui::render_camera(&cam));
            assert(std::fabs(cam.pos[0] - 10.0) < 1e-5);
        }

        // Two VisualFrameReady calls before one present (e.g. a non-presenting frame then a presenting one): newest wins.
        write_visual(kLiveWorld, 20.0, 0.0, 0.0, 0.0f, 1.0f, kW / kH, 0.1f, 2000.0f);
        write_visual(kLiveWorld, 25.0, 0.0, 0.0, 0.0f, 0.9f, kW / kH, 0.1f, 2000.0f);
        kui::g_test_presents.store(101);
        {
            krender::Camera cam{};
            assert(kui::render_camera(&cam));
            assert(std::fabs(cam.pos[0] - 25.0) < 1e-5 && std::fabs(cam.fov_y - 0.9f) < 1e-5f);
        }

        // Invalid visual pose (bad scale) is ignored; previous frame doesn't corrupt with NaN/bad scale.
        write_visual(kLiveWorld, 30.0, 0.0, 0.0, 0.0f, 1.0f, kW / kH, 0.1f, 2000.0f, /*sx=*/2.0f);
        kui::g_test_presents.store(102);
        {
            krender::Camera cam{};
            assert(kui::render_camera(&cam));
            assert(std::fabs(cam.pos[0] - 10.0) < 1e-5);  // fell back to input camera
        }

        // World stopping clears the visual camera at once.
        write_visual(kLiveWorld, 40.0, 0.0, 0.0, 0.0f, 1.0f, kW / kH, 0.1f, 2000.0f);
        if (world_cb) {
            double eye[3], forward[3], distance;
            assert(kui::render_frame_camera(eye, forward, &distance) && eye[0] == 40.0);
            KilnWorldEvent ev{};
            ev.size = sizeof ev;
            ev.kind = KILN_WORLD_CLIENT;
            ev.session = 2;
            ev.world = kLiveWorld;
            // A new session can reuse the previous address. A client without a STOPPING
            // notification must not read the old app renderer before the first new frame.
            ev.event = KILN_WORLD_STARTED;
            world_cb(&ev, world_user);
            assert(!kui::render_frame_camera(eye, forward, &distance));
            write_visual(kLiveWorld, 41.0, 0.0, 0.0, 0.0f, 1.0f, kW / kH, 0.1f, 2000.0f);
            assert(kui::render_frame_camera(eye, forward, &distance) && eye[0] == 41.0);
            ev.event = KILN_WORLD_STOPPING;
            const int before = kui::stages::ends;
            world_cb(&ev, world_user);
            assert(!kui::render_frame_camera(eye, forward, &distance));
            assert(kui::stages::ends == before + 1);
        }
        kui::g_test_presents.store(103);
        {
            krender::Camera cam{};
            assert(kui::render_camera(&cam));
            assert(std::fabs(cam.pos[0] - 10.0) < 1e-5);  // fell back to input camera
        }

        // Feature camera.rendered_snapshot off: render_install() still succeeds on render.camera alone.
        visual_feature = false;
        g_cam_on.store(false);
        g_visual_on.store(false);
        g_visual_frames.store(0);
        assert(kui::render_install());
        assert(g_cam_on.load() && !g_visual_on.load());
        write_input(55.0, 0.0, 0.0, 0.0f, 3.0f, kInputFov);
        kui::g_test_presents.store(104);
        {
            krender::Camera cam{};
            assert(kui::render_camera(&cam));
            assert(std::fabs(cam.pos[0] - 55.0) < 1e-5);
        }
        cam_sub().reset();
        visual_sub().reset();
        taps.clear();
        std::puts("render_host: visual camera alignment and fallback checks passed");
    }

    std::puts("render_host: all checks passed");
}
