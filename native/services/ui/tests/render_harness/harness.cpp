// SPDX-License-Identifier: MIT
// kiln.ui's offline render harness: Kiln's real UI drawing code (style.cpp's looks and fonts, theme.cpp's tokens, look,
// type, art and nine-slice drawing, game_art.cpp's reader, ui_scale.cpp's scale, render.cpp's styled text) on a headless
// Dear ImGui context, rasterised in software into PNGs. No game, GPU or Wine. The game's fonts and UI art come from the
// local game install when game_ui_data.py could read them (outside the tree), else from neutral placeholders
// (placeholders.h), so CI renders the same scenes. README.md says how to run it; later lanes compare its pictures with
// the design's plates (/mnt/Dongus/kiln-wave/dev32/out/kiln-ui-mock/renders, private).
//
//   ui-render-harness --out DIR [--game-data DIR] [--scene NAME] [--size WxH] [--player-scale S] [--text-scale T]
//   ui-render-harness --paths          the configuration paths the scenes ask for (game_ui_data.py reads them)
//   ui-render-harness --check          the scenes at 1920x1080, asserting what the pictures rely on (exit 1 otherwise)
#include <algorithm>
#include <atomic>
#include <cfloat>
#include <chrono>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <string>
#include <thread>
#include <vector>

#include "imgui.h"
#include "imgui_internal.h"
#include "../button_contrast.h"
#include "fake_game.h"
#include "font_metrics.h"
#include "character_preview.h"
#include "game_art.h"
#include "placeholders.h"
#include "png.h"
#include "raster.h"
#include "faces.h"
#include "render_texture.h"
#include "services/kiln_ui.h"
#include "services/kiln_ui_chrome.h"
#include "services/kiln_ui_theme.h"
#include "theme.h"
#include "theme_tokens.h"
#include "ui.h"
#include "window_skin.h"
#include "list_scroll.h"
#include "widgets.h"

// ---- kiln.ui's globals the pieces under test use (ui.cpp, vk.cpp, game.cpp in the game) ----
namespace kui {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 7;
std::atomic<bool> g_overlay_failed{false};
static thread_local bool t_frame = false;
bool in_frame() { return t_frame; }
static bool g_quiet = false;
void logf(int, const char* fmt, ...) {
    if (g_quiet) return;
    va_list ap;
    va_start(ap, fmt);
    std::fprintf(stderr, "[kiln.ui] ");
    std::vfprintf(stderr, fmt, ap);
    std::fputc('\n', stderr);
    va_end(ap);
}
KilnHandle next_handle() {
    static std::atomic<KilnHandle> h{1};
    return h++;
}
uint64_t now_ms() {
    return static_cast<uint64_t>(std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now().time_since_epoch()).count());
}
static float g_w = 1920, g_h = 1080;
KilnResult game_screen(KilnUiScreen* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    std::memset(out, 0, sizeof *out);
    out->size = sizeof *out;
    out->language = 1;  // en-us
    return KILN_OK;
}
void vk_status(KilnUiStatus* out) {
    out->width = static_cast<uint32_t>(g_w);
    out->height = static_cast<uint32_t>(g_h);
}
void vk_extent(uint32_t* w, uint32_t* h) {
    *w = static_cast<uint32_t>(g_w);
    *h = static_cast<uint32_t>(g_h);
}
uint64_t vk_presents() { return 0; }
// kiln.render's outlines are Windows glue (outline.cpp); the table's members are stand-ins here
KilnResult KILN_CALL outline_add(KilnOwner, KilnEntity, const KilnRenderOutline*, KilnHandle*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL outline_info(KilnHandle, KilnRenderOutlineInfo*) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL outline_remove(KilnHandle) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL outline_clear(KilnOwner) { return KILN_OK; }
KilnResult KILN_CALL outline_status(KilnRenderOutlineStatus*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL outline_shape(KilnHandle, KilnRenderOutlineShape*, void*, uint32_t) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL outline_shape_status(KilnRenderShapeStatus*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL outline_set_color(KilnHandle, uint32_t, uint32_t) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL outline_color(KilnHandle, KilnRenderOutlineColor*) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL outline_colors(KilnRenderOutlineColors*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL outline_copy(KilnHandle, KilnRenderOutlineCopy*) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL gate_outline_add(KilnOwner o, KilnEntity e, const KilnRenderOutline* p, KilnHandle* h) { return outline_add(o, e, p, h); }
KilnResult KILN_CALL gate_outline_remove(KilnHandle h) { return outline_remove(h); }
KilnResult KILN_CALL gate_outline_clear(KilnOwner o) { return outline_clear(o); }
// kiln.preview's draw lookup is the game's renderer glue (character_preview.cpp): no character preview is published here,
// so a preview image draws as its empty place (style.cpp's drawable)
bool preview_texture(KilnHandle, uint64_t*) { return false; }
// kiln.render's render textures are the overlay's Vulkan glue (render_texture.cpp): none exist here, so a texture's image
// draws as its empty place and the table's members are stand-ins
namespace rtex {
KilnResult KILN_CALL texture_photo(KilnOwner, KilnHandle, const KilnRenderCapture*, KilnRenderPhoto*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL camera_photo(KilnOwner, KilnHandle, const KilnCameraPhotoRequest*, KilnCameraPhoto*) { return KILN_ERR_UNAVAILABLE; }
bool texture_sample(KilnHandle, uint64_t*) { return false; }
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
// kiln.render's world faces are the overlay's Vulkan glue (faces.cpp, 0.2.0-dev.32.16): none draw here, and the table's
// members are stand-ins
namespace faces {
KilnResult KILN_CALL create(KilnOwner, const KilnRenderFaceBatch*, const KilnRenderFace*, uint32_t, KilnHandle*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL set(KilnHandle, const KilnRenderFace*, uint32_t) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL options(KilnHandle, const KilnRenderFaceBatch*) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL info(KilnHandle, KilnRenderFaceInfo*) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL release(KilnHandle) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL clear(KilnOwner) { return KILN_OK; }
KilnResult KILN_CALL status(KilnRenderFacesStatus*) { return KILN_ERR_UNAVAILABLE; }
}  // namespace faces
// kiln.render's scene surfaces are the overlay's Vulkan glue too (scene_surface.cpp, 0.2.0-dev.33.3): none draw here, and
// the table's members are stand-ins (render.cpp's table names them, so the harness failed to link in 33.3 without these)
namespace scene {
KilnResult KILN_CALL create(KilnOwner, const KilnRenderSurface*, KilnHandle*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL info(KilnHandle, KilnRenderSurfaceInfo*) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL release(KilnHandle) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL clear(KilnOwner) { return KILN_OK; }
KilnResult KILN_CALL status(KilnRenderSurfaceStatus*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL probe(KilnOwner, const KilnRenderSurface*, KilnHandle*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL probe_read(KilnOwner, KilnHandle, KilnRenderProbe*) { return KILN_ERR_UNAVAILABLE; }
}  // namespace scene
// kiln.render's frame watches and world meshes read the game's own frame (frame_stages.cpp, mesh_draw.cpp, 1.0): there is
// none here, and the table's members are stand-ins
namespace stages {
KilnResult KILN_CALL watch(KilnOwner, uint32_t, KilnHandle*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL read(KilnOwner, KilnHandle, KilnRenderStages*) { return KILN_ERR_NOT_FOUND; }
void retire(KilnOwner) {}
void invalidate(uint32_t) {}
}  // namespace stages
namespace work_time { KilnResult KILN_CALL read(KilnHandle, KilnRenderWork*) { return KILN_ERR_UNAVAILABLE; } }  // work_time.cpp (1.0): the same
namespace wview { KilnResult KILN_CALL query(KilnRenderViews*) { return KILN_ERR_UNAVAILABLE; } }  // view_room.cpp (1.0): the same
namespace wview {  // second_view.cpp (1.0): the same
KilnResult KILN_CALL view_set(KilnOwner, KilnHandle, const KilnRenderView*, KilnHandle*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL view_read(KilnOwner, KilnHandle, KilnRenderViewState*) { return KILN_ERR_UNAVAILABLE; }
void views_retire(KilnOwner) {}
}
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
}  // namespace mesh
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
// kiln.render's GPU frame clock reads the game's graphics device (gpu_frames.cpp, 0.2.0-dev.32.17): there is none here,
// and the table's member is a stand-in
namespace gpu_frames {
KilnResult KILN_CALL query(KilnRenderGpuFrames*) { return KILN_ERR_UNAVAILABLE; }
}  // namespace gpu_frames
// kiln.ui.widgets' input facts are input.cpp's in the game; here a scene chooses them (keyboard by default)
KilnUiWidgetsInput g_harness_input = wstate::snapshot(nullptr, KILN_UI_PAD_GLYPHS_AUTO);
KilnResult input_widgets_input(KilnUiWidgetsInput* out) {
    if (!out || out->size < sizeof(KilnUiWidgetsInput)) return KILN_ERR_INVALID_ARGUMENT;
    *out = g_harness_input;
    return KILN_OK;
}
KilnResult input_set_glyphs(uint32_t family) {  // as input.cpp's: the setting, and the family it resolves to (nothing detected)
    if (family > KILN_UI_PAD_GLYPHS_SWITCH) return KILN_ERR_INVALID_ARGUMENT;
    g_harness_input.glyph_setting = family;
    g_harness_input.glyphs = wstate::resolve_glyphs(family, KILN_UI_PAD_GLYPHS_AUTO);
    return KILN_OK;
}
}  // namespace kui

namespace {
using namespace harness;

// ---- the fake KilnApi ----
KilnTypesApi g_types{};
KilnAssetsApi g_assets{};
KilnAudioApi g_audio{};
KilnApi g_kapi{};
constexpr int64_t kFrameArg = 0x10;  // GameUiFrame gets system + 0x10 (docs/re/game-ui.md)

const void* KILN_CALL k_service(KilnStr name, uint32_t) {
    const std::string_view n(name.ptr, name.len);
    if (n == KILN_ASSETS_SERVICE) return &g_assets;
    if (n == KILN_TYPES_SERVICE) return G().types.empty() ? nullptr : &g_types;
    if (n == KILN_AUDIO_SERVICE) return &g_audio;
    return nullptr;
}
KilnResult KILN_CALL k_constant(KilnStr name, int64_t* out) {
    const std::string_view n(name.ptr, name.len);
    if (n == "ui/sys.frame_arg") *out = kFrameArg;
    else if (n == "ui/sys.canvas_w") *out = offsetof(Game::System, canvas_w);
    else if (n == "ui/sys.canvas_h") *out = offsetof(Game::System, canvas_h);
    else if (n == "ui/sys.viewport") *out = offsetof(Game::System, vx);
    else if (n == "ui/sys.px_per_unit") *out = offsetof(Game::System, ppu);
    else return KILN_ERR_NOT_FOUND;
    return KILN_OK;
}

void install_api() {
    g_types.header = {sizeof(KilnTypesApi), KILN_TYPES_VERSION};
    g_types.type_by_name = &ty_by_name;
    g_types.type_info = &ty_info;
    g_types.type_field = &ty_field;
    g_assets.header = {sizeof(KilnAssetsApi), KILN_ASSETS_VERSION};
    g_assets.resource_list = &a_list;
    g_assets.resource_read = &a_read;
    g_assets.blob_read = &a_blob;
    g_assets.texture_rgba = &a_tex;
    g_audio.header = {sizeof(KilnAudioApi), KILN_AUDIO_VERSION};
    g_audio.play = &au_play;
    g_kapi.size = sizeof g_kapi;
    g_kapi.abi_version = KILN_ABI_VERSION;
    g_kapi.service = &k_service;
    g_kapi.constant = &k_constant;
    kui::g_api = &g_kapi;
}

// The art the scenes ask for by path besides Kiln's names (art_path): the pad glyphs the hint bar will use.
// and the secondary stone's desaturated variant ("#grey").
const std::vector<std::string> kExtraArt = {
    "inputAssets.gamepadButtons.xbox.faceBottom", "inputAssets.gamepadButtons.xbox.faceRight",
    "inputAssets.gamepadButtons.playstation.faceBottom", "inputAssets.gamepadButtons.playstation.faceRight",
    "menu.button.standaloneSmall.background#grey",
    "icons.baseInfo.iconFlameAltar",  // plate 10's HUD line icon (scenes_chrome.inl)
};

// The configuration fields the scenes read (a variant reads its field), each once: Kiln's art names, every controller
// glyph of every family, the extras.
std::vector<std::string> art_paths() {
    std::vector<std::string> v(std::begin(kui::art::kArtPaths), std::end(kui::art::kArtPaths));
    for (uint32_t f = KILN_UI_PAD_XBOX; f <= KILN_UI_PAD_FAMILY_COUNT; ++f)
        for (uint32_t b = 0; b < KILN_UI_PAD_BUTTON_COUNT; ++b) v.emplace_back(kui::art::pad_path(f, b));
    for (const std::string& p : kExtraArt) {
        const std::string field = p.substr(0, p.find('#'));
        if (std::find(v.begin(), v.end(), field) == v.end()) v.push_back(field);
    }
    v.insert(v.end(), std::begin(kui::skin::kToneArt), std::end(kui::skin::kToneArt));  // the notices' tone icons (window_skin.h)
    return v;
}
std::vector<std::string> sound_paths() { return {std::begin(kui::art::kSoundPaths), std::end(kui::art::kSoundPaths)}; }

const KilnUiThemeApi* T() { return kui::theme_table(); }

// ---- a frame ----
Picture g_pic;
float g_player_scale = 1.0f;

// A stand-in for the game's picture behind the menu: a dim dusk landscape, blurred and darkened as the backdrop lane's
// blur will make it (the design's plates blur a screenshot; this is not the game's picture).
void paint_world() {
    for (int y = 0; y < g_pic.h; ++y) {
        const float v = static_cast<float>(y) / g_pic.h;
        for (int x = 0; x < g_pic.w; ++x) {
            const float u = static_cast<float>(x) / g_pic.w;
            float r = 52 + 50 * v + 20 * u, g = 62 + 34 * v, b = 74 + 8 * v - 20 * u;
            const float hx = u - 0.66f, hy = v - 0.58f, glow = std::exp(-(hx * hx * 7 + hy * hy * 30));
            r += 90 * glow, g += 60 * glow, b += 20 * glow;
            const float ridge = 0.70f + 0.05f * std::sin(u * 7.0f) + 0.02f * std::sin(u * 23.0f);
            if (v > ridge) r *= 0.45f, g *= 0.5f, b *= 0.5f;
            const float ex = std::max(std::fabs(u - 0.5f), std::fabs(v - 0.5f)) * 2, vig = 1 - 0.35f * std::clamp((ex - 0.4f) / 0.6f, 0.f, 1.f);
            uint8_t* d = g_pic.at(x, y);
            d[0] = static_cast<uint8_t>(std::clamp(r * 0.63f * vig, 0.f, 255.f));
            d[1] = static_cast<uint8_t>(std::clamp(g * 0.63f * vig, 0.f, 255.f));
            d[2] = static_cast<uint8_t>(std::clamp(b * 0.66f * vig, 0.f, 255.f));
            d[3] = 255;
        }
    }
}

template <class F>
void frame(F scene) {
    ImGuiIO& io = ImGui::GetIO();
    io.DisplaySize = ImVec2(kui::g_w, kui::g_h);
    io.DeltaTime = 1.0f / 60.0f;
    // the game's UI frame first (game.cpp after_frame): its canvas for the one UI scale
    static uint64_t ui_frame = 0;
    kui::scale_after_frame(reinterpret_cast<uintptr_t>(&G().sys) + kFrameArg, ++ui_frame);
    kui::style_frame_begin();
    ImGui::NewFrame();
    kui::t_frame = true;
    scene();
    kui::style_frame_end();
    kui::t_frame = false;
    ImGui::Render();
    update_textures(ImGui::GetDrawData());
}

// A scene's own art that is still loading this frame (art asked for by path, such as the hint bar's pad glyphs: the theme's
// counts cover Kiln's names only). The scene sets it each frame; render() waits for it too.
bool g_scene_loading = false;

// Runs frames until the game data the scene uses is in (fonts, art), then the last frame into the picture.
template <class F>
void render(F scene) {
    const uint64_t start = kui::now_ms();
    for (int i = 0; i < 2000; ++i) {
        g_scene_loading = false;
        frame(scene);
        KilnUiThemeStatus st{};
        st.size = sizeof st;
        T()->status(&st);
        const bool fonts = (st.game_fonts & 1) || G().fonts.empty();
        const bool art = st.data_state == 3 || (st.art_ready + st.art_missing >= KILN_UI_ART_COUNT && !g_scene_loading);
        if (fonts && art && i > 12) break;
        if (kui::now_ms() - start > 20000) {
            std::fprintf(stderr, "harness: game data still loading after 20 s; rendering what there is\n");
            break;
        }
        std::this_thread::sleep_for(std::chrono::milliseconds(5));
    }
    frame(scene);  // twice: images uploaded at the last frame begin are drawable now
    paint_world();
    frame(scene);
    rasterise(g_pic, ImGui::GetDrawData());
}

// ---- drawing helpers over the theme service (what the widget set of phase B wraps) ----
float S() {
    KilnUiScale s{};
    s.size = sizeof s;
    T()->scale(&s);
    return s.scale;
}
KilnUiTokens tokens() {
    KilnUiTokens t{};
    t.size = sizeof t;
    T()->tokens(&t);
    return t;
}
void text(uint32_t style, float x, float y, const char* s, float units = 0, uint32_t flags = 0, uint32_t layer = KILN_UI_LAYER_FOREGROUND) {
    T()->text(style, x, y, KilnStr{s, std::strlen(s)}, units, flags, layer);
}
ImVec2 text_size(uint32_t style, const char* s, float units = 0) {
    float w = 0, h = 0;
    T()->text_size(style, KilnStr{s, std::strlen(s)}, units, &w, &h);
    return ImVec2(w, h);
}
KilnUiArt art(uint32_t id) {
    KilnUiArt a{};
    a.size = sizeof a;
    T()->art(id, &a);
    return a;
}
KilnUiArt art_path(const std::string& p) {
    KilnUiArt a{};
    a.size = sizeof a;
    T()->art_path(KilnStr{p.data(), p.size()}, &a);
    return a;
}
// an art piece over a rectangle: its own nine-slice border with `edge` pixels per side (0: the source's at scale), tinted
bool nine_art(const KilnUiArt& a, float x0, float y0, float x1, float y1, uint32_t tint = 0, float edge = 0, uint32_t flags = 0,
              uint32_t layer = KILN_UI_LAYER_FOREGROUND, const float* edges = nullptr);
bool nine(uint32_t id, float x0, float y0, float x1, float y1, uint32_t tint = 0, float edge = 0, uint32_t flags = 0,
          uint32_t layer = KILN_UI_LAYER_FOREGROUND, const float* edges = nullptr) {
    return nine_art(art(id), x0, y0, x1, y1, tint, edge, flags, layer, edges);
}
bool nine_art(const KilnUiArt& a, float x0, float y0, float x1, float y1, uint32_t tint, float edge, uint32_t flags, uint32_t layer,
              const float* edges) {
    if (a.state != KILN_UI_ART_READY) return false;
    KilnUiNineSlice d{};
    d.size = sizeof d;
    d.layer = layer;
    d.x0 = x0, d.y0 = y0, d.x1 = x1, d.y1 = y1;
    for (int i = 0; i < 4; ++i) d.edge[i] = edges ? edges[i] : edge;
    d.scale = S() * 0.5f;
    d.tint = tint;
    d.flags = flags;
    return T()->nine_slice(a.image, &d) == KILN_OK;
}
void rect(float x0, float y0, float x1, float y1, uint32_t rgba, float thick = 0) {
    ImDrawList* d = ImGui::GetForegroundDrawList();
    const ImU32 c = IM_COL32(rgba >> 24, (rgba >> 16) & 255, (rgba >> 8) & 255, rgba & 255);
    if (thick > 0) d->AddRect(ImVec2(x0, y0), ImVec2(x1, y1), c, 0, 0, thick);
    else d->AddRectFilled(ImVec2(x0, y0), ImVec2(x1, y1), c);
}

// A panel as the design draws its detail pane: the body mask tinted PANEL, the ring pattern faint over it, the gold frame.
void panel(float x0, float y0, float x1, float y1, const KilnUiTokens& t, bool frame_full = true) {
    const float s = S();
    // the body under the ornamented frame has a margin the frame covers; a plain panel takes the plain body
    if (!nine(frame_full ? KILN_UI_ART_PANEL_SHAPE_FULL : KILN_UI_ART_PANEL_SHAPE, x0, y0, x1, y1, t.colors[KILN_UI_TOKEN_PANEL], 30 * s))
        rect(x0, y0, x1, y1, t.colors[KILN_UI_TOKEN_PANEL]);  // flat fallback
    nine(KILN_UI_ART_PANEL_PATTERN, x0 + 4 * s, y0 + 4 * s, x1 - 4 * s, std::min(y1, y0 + 300 * s), t.colors[KILN_UI_TOKEN_PATTERN], 0,
         KILN_UI_NINE_STRETCH);
    if (frame_full) nine(KILN_UI_ART_FRAME_FULL, x0 - 4 * s, y0 - 4 * s, x1 + 4 * s, y1 + 4 * s, 0, t.metrics[KILN_UI_METRIC_FRAME_EDGE] * s, KILN_UI_NINE_NO_CENTER);
    else nine(KILN_UI_ART_FRAME_MINIMAL, x0, y0 - 2 * s, x1, y1 + 2 * s, t.colors[KILN_UI_TOKEN_TRIM], 24 * s, KILN_UI_NINE_NO_CENTER);
}

// The game's buttons: primary (gold trim), secondary (plain stone), destructive; hover adds the back glow.
void button(float x, float y, float w, const char* label, int kind, bool hover, const KilnUiTokens& t) {
    const float s = S(), h = t.metrics[KILN_UI_METRIC_BUTTON_HEIGHT] * s;
    const float edges[4] = {t.metrics[KILN_UI_METRIC_BUTTON_EDGE] * s, h * 0.5f, t.metrics[KILN_UI_METRIC_BUTTON_EDGE] * s, h * 0.5f};
    const uint32_t base = kind == 2 ? KILN_UI_ART_BUTTON_DESTRUCTIVE : kind == 1 ? KILN_UI_ART_BUTTON_PLAIN : KILN_UI_ART_BUTTON;
    if (hover) nine(kind == 1 ? KILN_UI_ART_BUTTON_PLAIN_GLOW : KILN_UI_ART_BUTTON_GLOW, x - 8 * s, y - 8 * s, x + w + 8 * s, y + h + 8 * s,
                    (t.colors[KILN_UI_TOKEN_GOLD] & 0xffffff00u) | 0x73u, 0, 0, KILN_UI_LAYER_FOREGROUND, edges);
    // the secondary stone desaturated as the design has it (a "#grey" variant: a tint cannot take colour out)
    const KilnUiArt stone = kind == 1 ? art_path("menu.button.standaloneSmall.background#grey") : art(base);
    if (!nine_art(stone, x - 6 * s, y - 5 * s, x + w + 6 * s, y + h + 5 * s, 0, 0, 0, KILN_UI_LAYER_FOREGROUND, edges))
        rect(x, y, x + w, y + h, t.colors[kind == 2 ? KILN_UI_TOKEN_BAD : KILN_UI_TOKEN_SELECTED]);
    if (kind == 0) nine(KILN_UI_ART_BUTTON_ORNAMENT, x - 6 * s, y - 5 * s, x + w + 6 * s, y + h + 5 * s, t.colors[KILN_UI_TOKEN_TRIM], 0, 0,
                        KILN_UI_LAYER_FOREGROUND, edges);
    T()->text(KILN_TEXT_STYLE_UI_BUTTON, x + w * 0.5f, y + h * 0.5f, KilnStr{label, std::strlen(label)}, 0,
              KILN_RENDER_TEXT_CENTER_X | KILN_RENDER_TEXT_CENTER_Y, KILN_UI_LAYER_FOREGROUND);
}

// ---- scenes ----

// A plain ImGui window a mod writes, under push_look: the tokens applied to ImGui's style, the game's font.
void plain_window(const char* name, float x, float y, float w, float h) {
    static bool show = true, glow = false;
    static float radius = 160, warmth = 0.6f;
    static int light = 1;
    static char greeting[64] = "";
    ImGui::SetNextWindowPos(ImVec2(x, y), ImGuiCond_Always);
    ImGui::SetNextWindowSize(ImVec2(w, h), ImGuiCond_Always);
    ImGui::Begin(name, nullptr, ImGuiWindowFlags_NoSavedSettings | ImGuiWindowFlags_NoCollapse);
    ImGui::TextWrapped("Keeps every lantern in your base lit. Choose the light and how far it reaches; new lanterns take it at once.");
    ImGui::SeparatorText("LIGHT");
    ImGui::Checkbox("Show light reach", &show);
    ImGui::SameLine();
    ImGui::Checkbox("Glow at night", &glow);
    ImGui::SliderFloat("Reach (m)", &radius, 20, 300, "%.0f");
    ImGui::SliderFloat("Warmth", &warmth, 0, 1, "%.2f");
    const char* lights[] = {"Ember", "Moonlight", "Shroud lantern"};
    ImGui::Combo("Light", &light, lights, 3);
    ImGui::InputTextWithHint("Greeting", "Say hello to visitors", greeting, sizeof greeting);
    if (ImGui::BeginTabBar("tabs")) {
        if (ImGui::BeginTabItem("Lanterns")) {
            if (ImGui::BeginTable("t", 3, ImGuiTableFlags_RowBg | ImGuiTableFlags_BordersInnerH)) {
                ImGui::TableSetupColumn("Place");
                ImGui::TableSetupColumn("Light");
                ImGui::TableSetupColumn("On", ImGuiTableColumnFlags_WidthFixed);
                ImGui::TableHeadersRow();
                const char* rows[][2] = {{"Hearth", "Ember"}, {"Gatehouse", "Moonlight"}, {"Orchard", "Ember"}};
                for (auto& r : rows) {
                    ImGui::TableNextRow();
                    ImGui::TableNextColumn();
                    ImGui::TextUnformatted(r[0]);
                    ImGui::TableNextColumn();
                    ImGui::TextDisabled("%s", r[1]);
                    ImGui::TableNextColumn();
                    ImGui::TextUnformatted("Yes");
                }
                ImGui::EndTable();
            }
            ImGui::EndTabItem();
        }
        if (ImGui::BeginTabItem("History")) ImGui::EndTabItem();
        ImGui::EndTabBar();
    }
    ImGui::ProgressBar(0.5f, ImVec2(-1, 0), "3 of 6 relit");
    ImGui::Button("Apply to lanterns");
    ImGui::SameLine();
    ImGui::Button("Restore");
    ImGui::SameLine();
    ImGui::BeginDisabled();
    ImGui::Button("Undo");
    ImGui::EndDisabled();
    ImGui::End();
}

void scene_window() {
    const float s = S();
    const float W = kui::g_w, H = kui::g_h;
    // the default look
    if (T()->push_look(0)) {
        plain_window("Lantern Keeper##default", W * 0.5f - 820 * s, H * 0.5f - 400 * s, 780 * s, 800 * s);
        T()->pop();
    }
    // the same window with a mod's override: its own panel, gold focus turned ember, a larger body
    KilnUiTokenOverride o{};
    o.size = sizeof o;
    o.color_mask = (1ull << KILN_UI_TOKEN_PANEL) | (1ull << KILN_UI_TOKEN_GOLD) | (1ull << KILN_UI_TOKEN_SLIDER_FILL) |
                   (1ull << KILN_UI_TOKEN_TRIM) | (1ull << KILN_UI_TOKEN_TAB_RULE);
    o.colors[KILN_UI_TOKEN_PANEL] = 0x2b2c2cffu;
    o.colors[KILN_UI_TOKEN_GOLD] = 0xed854affu;
    o.colors[KILN_UI_TOKEN_SLIDER_FILL] = 0xd9773cffu;
    o.colors[KILN_UI_TOKEN_TRIM] = 0xf2a46cffu;
    o.colors[KILN_UI_TOKEN_TAB_RULE] = 0xed854affu;
    if (T()->push_tokens(&o) == KILN_OK) {
        if (T()->push_look(0)) {
            plain_window("Lantern Keeper (a mod's own tokens)##mod", W * 0.5f + 40 * s, H * 0.5f - 400 * s, 780 * s, 800 * s);
            T()->pop();
        }
        T()->pop();
    }
    const KilnUiTokens t = tokens();
    text(KILN_TEXT_STYLE_UI_MARK, W * 0.5f - 820 * s, H * 0.5f - 440 * s, "PLAIN IMGUI WINDOW  .  PUSH_LOOK");
    text(KILN_TEXT_STYLE_UI_MARK, W * 0.5f + 40 * s, H * 0.5f - 440 * s, "THE SAME, WITH A MOD'S PUSH_TOKENS");
    (void)t;
}

void scene_type() {
    const float s = S(), W = kui::g_w;
    const KilnUiTokens t = tokens();
    const float x0 = (W - 1500 * s) * 0.5f, y0 = 70 * s;
    panel(x0, y0, x0 + 1500 * s, y0 + 940 * s, t, false);
    struct Row {
        uint32_t id;
        const char* name;
        const char* sample;
    } rows[] = {
        {KILN_TEXT_STYLE_UI_SCREEN_TITLE, "Screen title  46 bold caps .035", "Installed mods"},
        {KILN_TEXT_STYLE_UI_WINDOW_TITLE, "Window title  43 bold", "Flame Altars"},
        {KILN_TEXT_STYLE_UI_SUBSECTION, "Subsection  30 bold", "Hearth & Home"},
        {KILN_TEXT_STYLE_UI_LIST_NAME, "List name  25 bold", "Cartographer's Journal"},
        {KILN_TEXT_STYLE_UI_BODY, "Body  24", "Keep a ledger of your Flame Altars and pin one to your compass."},
        {KILN_TEXT_STYLE_UI_CONTROL, "Control  21", "Nearest altar   160 m   Client & server"},
        {KILN_TEXT_STYLE_UI_SECONDARY, "Secondary  18", "Iona Vale . Kiln . version 1.4.2"},
        {KILN_TEXT_STYLE_UI_CAPTION, "Caption  16 bold caps .095", "Installation"},
        {KILN_TEXT_STYLE_UI_MARK, "Mark  14 bold caps .095", "Kiln mod"},
        {KILN_TEXT_STYLE_UI_TAB, "Tab  18 bold caps .045", "All   On   Off   Needs restart"},
        {KILN_TEXT_STYLE_UI_BUTTON, "Button  21 bold", "Open altar ledger"},
        {KILN_TEXT_STYLE_UI_KEYCAP, "Key cap  15 bold", "Ctrl   Esc   Q   E"},
        {KILN_TEXT_STYLE_UI_PLACEHOLDER, "Placeholder  22 italic", "Search mods or authors"},
    };
    float y = y0 + 40 * s;
    text(KILN_TEXT_STYLE_UI_CAPTION, x0 + 40 * s, y, "Kiln's type scale  (KILN_TEXT_STYLE_UI_*, the game's Harmonique Display)");
    y += 44 * s;
    for (const Row& r : rows) {
        const float lh = t.type[kui::theme::type_index(r.id)].size * t.type[kui::theme::type_index(r.id)].line_height * s;
        text(KILN_TEXT_STYLE_UI_SECONDARY, x0 + 40 * s, y + std::max(0.0f, lh - 24 * s) * 0.5f, r.name);
        if (r.id == KILN_TEXT_STYLE_UI_KEYCAP) {  // key caps on their caps
            float x = x0 + 470 * s;
            for (const char* k : {"Ctrl", "Esc", "Q", "E"}) {
                const ImVec2 ts = text_size(r.id, k);
                const float w = std::max(27 * s, ts.x + 12 * s), h = 25 * s;
                if (!nine(KILN_UI_ART_ROUNDED_BOX, x, y, x + w, y + h, t.colors[KILN_UI_TOKEN_KEYCAP], t.metrics[KILN_UI_METRIC_KEYCAP_RADIUS] * 2 * s))
                    rect(x, y, x + w, y + h, t.colors[KILN_UI_TOKEN_KEYCAP]);
                rect(x, y + h - 2 * s, x + w, y + h, t.colors[KILN_UI_TOKEN_KEYCAP_SHADE]);
                text(r.id, x + w * 0.5f, y + h * 0.5f, k, 0, KILN_RENDER_TEXT_CENTER_X | KILN_RENDER_TEXT_CENTER_Y);
                x += w + 10 * s;
            }
        } else {
            text(r.id, x0 + 470 * s, y, r.sample);
        }
        y += std::max(lh, 26 * s) + 14 * s;
    }
    // the four faces and the player's text steps
    y += 10 * s;
    rect(x0 + 40 * s, y, x0 + 1460 * s, y + 1, t.colors[KILN_UI_TOKEN_RULE]);
    y += 18 * s;
    text(KILN_TEXT_STYLE_UI_CAPTION, x0 + 40 * s, y, "Faces");
    float x = x0 + 470 * s;
    for (uint32_t id : {KILN_TEXT_STYLE_UI_BODY, KILN_TEXT_STYLE_UI_LIST_NAME, KILN_TEXT_STYLE_UI_PLACEHOLDER}) {
        const char* label = id == KILN_TEXT_STYLE_UI_BODY ? "Regular" : id == KILN_TEXT_STYLE_UI_LIST_NAME ? "Bold" : "Italic";
        text(id, x, y, label, 24);
        x += text_size(id, label, 24).x + 40 * s;
    }
    y += 50 * s;
    text(KILN_TEXT_STYLE_UI_CAPTION, x0 + 40 * s, y, "Text scale 0.8 1.0 1.2 1.4");
    x = x0 + 470 * s;
    for (float k : {0.8f, 1.0f, 1.2f, 1.4f}) {
        text(KILN_TEXT_STYLE_UI_BODY, x, y, "Embervale", 24 * k);
        x += text_size(KILN_TEXT_STYLE_UI_BODY, "Embervale", 24 * k).x + 36 * s;
    }
}

void scene_panel() {
    const float s = S(), W = kui::g_w, H = kui::g_h;
    const KilnUiTokens t = tokens();
    // the detail pane: frame, body, pattern
    const float x0 = W * 0.5f - 900 * s, y0 = H * 0.5f - 420 * s, x1 = x0 + 700 * s, y1 = y0 + 840 * s;
    panel(x0, y0, x1, y1, t);
    float y = y0 + 260 * s;
    text(KILN_TEXT_STYLE_UI_MARK, x0 + 36 * s, y0 + 230 * s, "Kiln mod");
    text(KILN_TEXT_STYLE_UI_WINDOW_TITLE, x0 + 36 * s, y, "Flame Altars");
    y += 60 * s;
    text(KILN_TEXT_STYLE_UI_SECONDARY, x0 + 36 * s, y, "By Iona Vale  .  Version 1.4.2");
    y += 40 * s;
    text(KILN_TEXT_STYLE_UI_BODY, x0 + 36 * s, y, "Keep a ledger of your Flame Altars.");
    y += 34 * s;
    text(KILN_TEXT_STYLE_UI_BODY, x0 + 36 * s, y, "Pin an altar to your compass.");
    y += 60 * s;
    text(KILN_TEXT_STYLE_UI_CAPTION, x0 + 36 * s, y, "Installation");
    nine(KILN_UI_ART_SEPARATOR_LEFT, x0 + 200 * s, y + 8 * s, x1 - 36 * s, y + 12 * s, t.colors[KILN_UI_TOKEN_DIVIDER], 0, KILN_UI_NINE_STRETCH);
    y += 44 * s;
    for (auto [k, v] : {std::pair{"Runs on", "Client & server"}, std::pair{"Load order", "Position 1"}}) {
        text(KILN_TEXT_STYLE_UI_CONTROL, x0 + 36 * s, y, k);
        text(KILN_TEXT_STYLE_UI_CONTROL, x1 - 36 * s, y, v, 0, KILN_RENDER_TEXT_RIGHT);
        nine(KILN_UI_ART_HAIRLINE, x0 + 36 * s, y + 34 * s, x1 - 36 * s, y + 36 * s, t.colors[KILN_UI_TOKEN_RULE], 0, KILN_UI_NINE_STRETCH);
        y += 44 * s;
    }
    button(x0 + 36 * s, y1 - 90 * s, 240 * s, "Open altar ledger", 0, false, t);
    button(x0 + 300 * s, y1 - 90 * s, 140 * s, "Settings", 1, false, t);

    // the buttons in their states, the toggles, a slider, the scroll rail
    const float bx = W * 0.5f - 120 * s;
    float by = y0 + 20 * s;
    text(KILN_TEXT_STYLE_UI_CAPTION, bx, by, "Buttons: primary, secondary, destructive; hover adds the back glow");
    by += 50 * s;
    for (int kind = 0; kind < 3; ++kind) {
        const char* label = kind == 0 ? "Open ledger" : kind == 1 ? "Cancel" : "Remove pin";
        button(bx, by, 200 * s, label, kind, false, t);
        button(bx + 250 * s, by, 200 * s, label, kind, true, t);
        button(bx + 500 * s, by, 320 * s, label, kind, false, t);  // the same art, wider: the caps keep their shape
        by += 80 * s;
    }
    by += 10 * s;
    text(KILN_TEXT_STYLE_UI_CAPTION, bx, by, "Toggles, slider, scroll rail");
    by += 46 * s;
    nine(KILN_UI_ART_TOGGLE_OFF, bx, by, bx + 58 * s, by + 39 * s, 0, 0, KILN_UI_NINE_STRETCH);
    text(KILN_TEXT_STYLE_UI_CONTROL, bx + 64 * s, by + 8 * s, "Off");
    nine(KILN_UI_ART_TOGGLE_ON, bx + 150 * s, by, bx + 208 * s, by + 39 * s, 0, 0, KILN_UI_NINE_STRETCH);
    text(KILN_TEXT_STYLE_UI_CONTROL, bx + 214 * s, by + 8 * s, "On");
    // slider: the track flat with the fill, the game's knob
    const float sx = bx + 320 * s, sw = 240 * s, sy = by + 16 * s, fill = 0.6f;
    rect(sx, sy, sx + sw, sy + 7 * s, t.colors[KILN_UI_TOKEN_FIELD]);
    rect(sx, sy, sx + sw * fill, sy + 7 * s, t.colors[KILN_UI_TOKEN_SLIDER_FILL]);
    rect(sx, sy, sx + sw, sy + 7 * s, 0x777166ffu, 1);
    nine(KILN_UI_ART_SLIDER_KNOB, sx + sw * fill - 12 * s, sy - 9 * s, sx + sw * fill + 12 * s, sy + 16 * s, 0, 0, KILN_UI_NINE_STRETCH);
    text(KILN_TEXT_STYLE_UI_CONTROL, sx + sw + 16 * s, by + 6 * s, "160 m");
    // a scroll rail and its thumb: the end caps kept at any length
    const float rx = bx + 880 * s;
    nine(KILN_UI_ART_SCROLL_TRACK, rx, by - 120 * s, rx + 25 * s, by + 260 * s, 0, 0, 0, KILN_UI_LAYER_FOREGROUND,
         std::array<float, 4>{12.5f * s, 15 * s, 12.5f * s, 15 * s}.data());
    nine(KILN_UI_ART_SCROLL_THUMB, rx, by - 100 * s, rx + 25 * s, by - 10 * s, 0, 0, 0, KILN_UI_LAYER_FOREGROUND,
         std::array<float, 4>{12.5f * s, 16 * s, 12.5f * s, 16 * s}.data());
    // frames at other sizes: the same frame art, the corners kept
    by += 110 * s;
    text(KILN_TEXT_STYLE_UI_CAPTION, bx, by, "One frame at three sizes");
    by += 40 * s;
    panel(bx, by, bx + 180 * s, by + 120 * s, t);
    panel(bx + 230 * s, by, bx + 580 * s, by + 180 * s, t);
    nine(KILN_UI_ART_FRAME_SIMPLE, bx + 630 * s, by, bx + 820 * s, by + 220 * s, 0, 24 * s, KILN_UI_NINE_NO_CENTER);
}

void scene_masks() {
    const float s = S(), W = kui::g_w;
    const KilnUiTokens t = tokens();
    const uint32_t masks[] = {KILN_UI_ART_PANEL_SHAPE, KILN_UI_ART_CARD, KILN_UI_ART_CARD_OUTLINE, KILN_UI_ART_ROUNDED_BOX,
                              KILN_UI_ART_ROUNDED_OUTLINE, KILN_UI_ART_CIRCLE, KILN_UI_ART_CIRCLE_OUTLINE, KILN_UI_ART_DIAMOND,
                              KILN_UI_ART_TRIANGLE, KILN_UI_ART_SOFT_GLOW, KILN_UI_ART_GLOW_SMALL, KILN_UI_ART_SLOT, KILN_UI_ART_ROW_BAND,
                              KILN_UI_ART_GRADIENT_RIGHT};
    const char* names[] = {"panel shape", "card", "card outline", "rounded box", "rounded outline", "circle", "circle outline",
                           "diamond", "triangle", "soft glow", "glow box", "item slot", "row band", "gradient"};
    const int tints[] = {KILN_UI_TOKEN_INK, KILN_UI_TOKEN_PANEL, KILN_UI_TOKEN_GOLD, KILN_UI_TOKEN_TRIM, KILN_UI_TOKEN_EMBER,
                         KILN_UI_TOKEN_OK, KILN_UI_TOKEN_INFO, KILN_UI_TOKEN_WARN, KILN_UI_TOKEN_BAD, KILN_UI_TOKEN_FOCUS_FILL};
    const float cell = 56 * s, x0 = (W - (220 * s + 10 * (cell + 18 * s))) * 0.5f, y0 = 50 * s;
    rect(x0 - 30 * s, y0 - 30 * s, x0 + 220 * s + 10 * (cell + 18 * s) + 20 * s, y0 + 90 * s + 14 * (cell + 6 * s), t.colors[KILN_UI_TOKEN_BAR]);
    text(KILN_TEXT_STYLE_UI_CAPTION, x0, y0, "The game's white masks tinted with Kiln's tokens (nine_slice, one piece or nine)");
    for (int c = 0; c < 10; ++c)
        text(KILN_TEXT_STYLE_UI_MARK, x0 + 220 * s + c * (cell + 18 * s) + cell * 0.5f, y0 + 36 * s, kui::theme::kColorNames[tints[c]], 0,
             KILN_RENDER_TEXT_CENTER_X);
    for (int r = 0; r < 14; ++r) {
        const float y = y0 + 64 * s + r * (cell + 6 * s);
        text(KILN_TEXT_STYLE_UI_CONTROL, x0, y + cell * 0.5f, names[r], 0, KILN_RENDER_TEXT_CENTER_Y);
        for (int c = 0; c < 10; ++c) {
            const float x = x0 + 220 * s + c * (cell + 18 * s);
            const bool wide = masks[r] == KILN_UI_ART_ROW_BAND || masks[r] == KILN_UI_ART_GRADIENT_RIGHT;
            nine(masks[r], wide ? x - 9 * s : x, y + (wide ? cell * 0.3f : 0), wide ? x + cell + 9 * s : x + cell, y + (wide ? cell * 0.7f : cell),
                 t.colors[tints[c]], 14 * s);
        }
    }
}

#include "scene_components.h"  // plate 13: kiln.ui.widgets in every state (lane B1)
#include "scene_library.h"  // plates 01, 12, 15: kiln.ui.widgets' lists (lane B2)
#include "scenes_chrome.inl"  // kiln.ui.chrome: plates 09 and 10, an existing mod's window (after the widgets: their ks())

struct Scene {
    const char* name;
    void (*draw)();
};
const Scene kScenes[] = {{"window", &scene_window}, {"type", &scene_type}, {"panel", &scene_panel}, {"masks", &scene_masks},
                         {"flame-altars", &scene_flame_altars}, {"notices", &scene_notices}, {"mod-window", &scene_mod_window},
                         {"components", &scene_components}, {"hints", &scene_hints},
                         {"library", &scene_library}, {"library-scrolled", &scene_library_scrolled}, {"library-pad", &scene_library_pad}};

void setup_imgui() {
    IMGUI_CHECKVERSION();
    ImGui::CreateContext();
    ImGuiIO& io = ImGui::GetIO();
    io.IniFilename = nullptr;
    io.ConfigFlags |= ImGuiConfigFlags_NavEnableKeyboard;
    io.BackendFlags |= ImGuiBackendFlags_RendererHasTextures;
    io.Fonts->TexDesiredFormat = ImTextureFormat_RGBA32;
    bool base = false;
    for (const char* p : {"/usr/share/fonts/noto/NotoSans-Regular.ttf", "/usr/share/fonts/TTF/NotoSans-Regular.ttf",
                          "/usr/share/fonts/TTF/DejaVuSans.ttf", "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf"})
        if (std::FILE* f = std::fopen(p, "rb")) {
            std::fclose(f);
            if (io.Fonts->AddFontFromFileTTF(p, 16.0f)) {
                base = true;
                break;
            }
        }
    if (!base) io.Fonts->AddFontDefault();
}

void set_size(int w, int h, float game_ui_scale) {
    kui::g_w = static_cast<float>(w);
    kui::g_h = static_cast<float>(h);
    g_pic.resize(w, h);
    // the game's canvas for this window at its UI scale (docs/re/game-ui.md "Canvas")
    const float base = std::min(w / 1920.0f, h / 1080.0f), sgame = game_ui_scale > 0 ? game_ui_scale : 1;
    const float a = (static_cast<float>(w) / h) / (1920.0f / 1080.0f);
    auto& sys = G().sys;
    sys.canvas_w = 1920 * sgame * std::max(1.0f, a);
    sys.canvas_h = 1080 * sgame * std::max(1.0f, 1 / a);
    sys.vx = sys.vy = 0;
    sys.vw = static_cast<float>(w);
    sys.vh = static_cast<float>(h);
    sys.ppu = base / sgame;
}

// Fields only the check reads, added to the configuration of either source before anything reads it (no worker runs yet):
//  - kilnCheck.otherBorder: TAB_GLOW's picture (menu.tabHighlight) as a nine-slice texture with another border, as the game
//    has it (menu.tabHighlight and testParameters.testNineSliceTexture share one texture, borders 0.25 all round and 0.25
//    left only);
//  - kilnCheck.wrongType: a field whose `image` is a 4-byte number, not a texture reference (what a game update that
//    changed the type looks like), over bytes that hold a real texture's GUID.
constexpr float kOtherBorder[4] = {0.1f, 0, 0, 0};
void add_check_fields() {
    Game& g = G();
    // a dotted path's offset below the bundle (the game's layout lists base classes' fields flattened; the placeholders
    // give their leaves absolute offsets below structs at 0)
    uint64_t tab = 0;
    const FType* t = g.type("keen::FbUiBundle");
    std::string rest = std::string(kui::art::kArtPaths[KILN_UI_ART_TAB_GLOW]) + ".image";
    for (bool found = true; t && found && !rest.empty();) {
        const size_t dot = rest.find('.');
        const std::string seg = rest.substr(0, dot);
        found = false;
        for (const FField& f : t->fields)
            if (f.name == seg) {
                tab += f.offset;
                t = f.type;
                found = true;
                break;
            }
        rest = dot == std::string::npos ? "" : rest.substr(dot + 1);
        if (!found) t = nullptr;
    }
    if (!t || tab + 16 > g.bundle.size()) return;  // the check then fails on these fields: said there
    const uint64_t at = (g.bundle.size() + 15) & ~uint64_t(15);
    g.bundle.resize(at + 64, 0);
    std::memcpy(g.bundle.data() + at, g.bundle.data() + tab, 16);
    std::memcpy(g.bundle.data() + at + 16, kOtherBorder, sizeof kOtherBorder);
    put_path("kilnCheck.otherBorder", g.type("keen::UiNineSliceTexture"), at);
    std::memcpy(g.bundle.data() + at + 32, g.bundle.data() + tab, 16);
    FType* u32 = g.type("keen::uint32");
    if (!u32->size) u32->size = 4, u32->kind = KILN_TYPE_U32;
    put_path("kilnCheck.wrongType.image", u32, at + 32);
}

// Ends the process without static destructors: kiln.ui's workers (game_art.cpp's reader, style.cpp's font reads) are
// detached threads, as in the game, and may still be finishing an ask when the scenes are done.
[[noreturn]] void finish(int rc) {
    std::fflush(stdout);
    std::fflush(stderr);
    std::_Exit(rc);
}

int check() {
    // the pictures rely on: the theme's service answering, the scale from the game's canvas, every Kiln art name and
    // sound resolved, the italic faces in the atlas (with the game or the placeholders' serif), styled text measuring
    int fail = 0;
    auto req = [&](bool ok, const char* what) {
        std::printf("%s %s\n", ok ? "ok  " : "FAIL", what);
        fail += ok ? 0 : 1;
    };
    set_size(1920, 1080, 1);
    // a mod asking for a sound's field as art before Kiln asks for its sounds: the sound must still be found
    art_path(kui::art::kSoundPaths[KILN_UI_SOUND_HOVER]);
    T()->preload();
    const std::vector<std::string> later = {"kilnCheck.otherBorder", "kilnCheck.wrongType"};
    for (const std::string& p : kExtraArt) art_path(p);  // the first ask starts the read
    for (const std::string& p : later) art_path(p);
    render(&scene_masks);
    auto loading = [&] {
        bool any = false;
        for (const std::string& p : kExtraArt) any = any || art_path(p).state == KILN_UI_ART_LOADING;
        for (const std::string& p : later) any = any || art_path(p).state == KILN_UI_ART_LOADING;
        return any;
    };
    for (int i = 0; i < 400 && loading(); ++i) {
        frame([] {});
        std::this_thread::sleep_for(std::chrono::milliseconds(5));
    }
    KilnUiScale sc{};
    sc.size = sizeof sc;
    req(T()->scale(&sc) == KILN_OK && sc.source == KILN_UI_SCALE_GAME && std::fabs(sc.scale - g_player_scale) < 1e-4f,
        "scale: the game's canvas (1 at 1080p)");
    KilnUiThemeStatus st{};
    st.size = sizeof st;
    T()->status(&st);
    req(st.data_state == 2, "the UI configuration read");
    {
        int ready = 0;
        for (uint32_t id = 0; id < KILN_UI_ART_COUNT; ++id) ready += art(id).state == KILN_UI_ART_READY;
        // the missing ones are the check's own: the sound field asked as art, kilnCheck.wrongType
        req(ready == KILN_UI_ART_COUNT && st.art_ready >= KILN_UI_ART_COUNT && st.art_missing <= 2, "every KILN_UI_ART_* ready");
    }
    req(st.sounds_found == KILN_UI_SOUND_COUNT, "every KILN_UI_SOUND_* found");
    req(G().fonts.empty() || st.game_fonts == 15, "regular, bold, italic and bold italic faces in the atlas");
    for (const std::string& p : kExtraArt) req(art_path(p).state == KILN_UI_ART_READY, ("art_path " + p).c_str());
    req(art_path("menu.noSuchField").state == KILN_UI_ART_MISSING || art_path("menu.noSuchField").state == KILN_UI_ART_LOADING,
        "an unknown field is not drawn");
    // every controller glyph of every family resolves (a hint bar never falls back to its circle): ask each, then wait
    {
        auto pad = [](uint32_t f, uint32_t b) {
            KilnUiArt a{};
            a.size = sizeof a;
            T()->pad_glyph(f, b, &a);
            return a;
        };
        int missing = 0, loading = 1;
        for (int i = 0; i < 800 && loading; ++i) {
            loading = missing = 0;
            for (uint32_t f = KILN_UI_PAD_XBOX; f <= KILN_UI_PAD_FAMILY_COUNT; ++f)
                for (uint32_t b = 0; b < KILN_UI_PAD_BUTTON_COUNT; ++b) {
                    const uint32_t st = pad(f, b).state;
                    loading += st == KILN_UI_ART_LOADING;
                    missing += st == KILN_UI_ART_MISSING || st == KILN_UI_ART_FAILED;
                }
            frame([] {});
            if (loading) std::this_thread::sleep_for(std::chrono::milliseconds(5));
        }
        char b[160];
        std::snprintf(b, sizeof b, "every pad glyph (%d families x %d buttons) is the game's picture: %d missing, %d loading",
                      KILN_UI_PAD_FAMILY_COUNT, KILN_UI_PAD_BUTTON_COUNT, missing, loading);
        req(missing == 0 && loading == 0, b);
        KilnUiArt bad{};
        bad.size = sizeof bad;
        req(T()->pad_glyph(KILN_UI_PAD_FAMILY_COUNT + 1, 0, &bad) == KILN_ERR_NOT_FOUND, "no fourth pad family");
        // CURRENT: Xbox until the widgets tell the theme, then their family
        req(pad(KILN_UI_PAD_CURRENT, KILN_UI_PAD_FACE_BOTTOM).image == pad(KILN_UI_PAD_XBOX, KILN_UI_PAD_FACE_BOTTOM).image,
            "the current family is Xbox until it is known");
        kui::theme_set_pad_family(KILN_UI_PAD_PLAYSTATION);
        req(pad(KILN_UI_PAD_CURRENT, KILN_UI_PAD_FACE_BOTTOM).image == pad(KILN_UI_PAD_PLAYSTATION, KILN_UI_PAD_FACE_BOTTOM).image,
            "then the family the widgets set");
        kui::theme_set_pad_family(KILN_UI_PAD_XBOX);
        // shared pictures load once: Xbox's and PlayStation's d-pad are one image
        if (G().source == "game")
            req(pad(KILN_UI_PAD_XBOX, KILN_UI_PAD_DPAD).image == pad(KILN_UI_PAD_PLAYSTATION, KILN_UI_PAD_DPAD).image,
                "a picture two fields share is one image");
    }
    const KilnUiArt framed = art(KILN_UI_ART_FRAME_FULL);
    req(framed.border[0] > 0.2f && framed.border[0] < 0.3f, "the frame's nine-slice border from the configuration");
    {
        // one picture, two borders: each field draws with its own (nine_slice takes an image's border by its handle)
        const KilnUiArt glow = art(KILN_UI_ART_TAB_GLOW), other = art_path("kilnCheck.otherBorder");
        float gb[4] = {}, ob[4] = {};
        const bool gk = kui::art_border(glow.image, gb), ok = kui::art_border(other.image, ob);
        req(glow.state == KILN_UI_ART_READY && other.state == KILN_UI_ART_READY && glow.image != other.image,
            "a picture two fields share with different borders is one image per border");
        // the game's is 0.25 all round; the placeholders' is a plain gradient (no border: nine_slice stretches it)
        const bool glow_sliced = glow.border[0] > 0 || glow.border[1] > 0 || glow.border[2] > 0 || glow.border[3] > 0;
        req(gk == glow_sliced && (!gk || std::memcmp(gb, glow.border, sizeof gb) == 0) && (G().source != "game" || glow.border[1] > 0),
            "the tab glow draws with its own border");
        req(ok && std::memcmp(ob, kOtherBorder, sizeof ob) == 0 && std::memcmp(other.border, kOtherBorder, sizeof ob) == 0,
            "the other field draws with its border");
        // a field whose `image` is not a texture reference (its type changed in a game update) is missing, not a guess
        req(art_path("kilnCheck.wrongType").state == KILN_UI_ART_MISSING, "a field of another type is missing, not read as a GUID");
    }
    {
        // ImGui truncates scaled sizes: at 1280x720 and on the Steam Deck (1280x800) the UI scale is 0.667, where a 1-unit
        // hairline would truncate to 0 and every border, separator and the text cursor vanish
        ImGuiStyle st;
        kui::theme_make_style(kui::theme::defaults(), 1280.0f / 1920.0f, 1.2f, st);
        // The current game look uses theme tokens. The classic style host test stubs this path.
        for (float opacity : {1.0f, 0.10f, 0.0f}) {
            ImGuiStyle sample = st;
            sample.Colors[ImGuiCol_WindowBg].w = opacity;
            for (int slot : {ImGuiCol_Button, ImGuiCol_ButtonHovered, ImGuiCol_ButtonActive}) {
                const double dark = kui::test::button_contrast(sample, slot, 0);
                const double bright = kui::test::button_contrast(sample, slot, 1);
                std::printf("game %.2f %s contrast %.2f dark, %.2f bright\n", opacity, ImGui::GetStyleColorName(slot), dark, bright);
                req(dark >= 4.5 && bright >= 4.5, "plain game button label contrast >= 4.5");
            }
        }
        req(st.WindowBorderSize >= 1 && st.FrameBorderSize >= 1 && st.PopupBorderSize >= 1 && st.ChildBorderSize >= 1 &&
                st.SeparatorSize >= 1 && st.SeparatorTextBorderSize >= 1 && st.TabBarBorderSize >= 1 && st.InputTextCursorSize >= 1 &&
                st.TabBarOverlineSize >= 1,
            "hairlines stay one pixel at UI scale 0.667 (720p, the Steam Deck)");
        req(st.TabBorderSize == 0 && st.ImageBorderSize == 0, "sizes the tokens make 0 stay 0");
        kui::theme_make_style(kui::theme::defaults(), 2.0f, 1.2f, st);
        req(st.WindowBorderSize == 2 && st.TabBarOverlineSize == 4, "and scale at 4K");
    }
    // sounds through kiln.audio: each once, hover held back by its cooldown
    G().plays.clear();
    for (uint32_t i = 0; i < KILN_UI_SOUND_COUNT; ++i) T()->sound(i);
    T()->sound(KILN_UI_SOUND_HOVER);
    req(G().plays.size() == KILN_UI_SOUND_COUNT, "each sound played once, the second hover held back");
    req(!G().plays.empty() && G().plays[0].scene == KILN_AUDIO_SCENE_UI, "on the game's Ui scene");
    KilnUiThemePlayer p{};
    p.size = sizeof p;
    p.text_scale = 1.0f;
    p.sounds = 0;
    T()->set_player(&p);
    req(T()->sound(KILN_UI_SOUND_CONFIRM) == KILN_ERR_UNAVAILABLE, "the player's off switch");
    p.sounds = 1;
    T()->set_player(&p);
    // styled text measures with the UI scale and the text scale
    float w1 = 0, w2 = 0;
    frame([&] {
        float h = 0;
        T()->text_size(KILN_TEXT_STYLE_UI_BODY, KilnStr{"Embervale", 9}, 0, &w1, &h);
    });
    p.text_scale = 1.4f;
    T()->set_player(&p);
    frame([&] {
        float h = 0;
        T()->text_size(KILN_TEXT_STYLE_UI_BODY, KilnStr{"Embervale", 9}, 0, &w2, &h);
    });
    p.text_scale = 1.0f;
    T()->set_player(&p);
    req(w1 > 20 && std::fabs(w2 / w1 - 1.4f) < 0.06f, "text scale 1.4 makes body text 1.4 times wider");
    // sizes are ems, as the game and the design (font_metrics.h): at plate 13's own scale (2400x2520, the game's UI scale
    // 1.25: 1 pixel per unit) the plate's strings measure, in pixels of advance: "Primary button" (body, 25 units) 167,
    // "Destructive button" 208, the sheet title "DEFAULT COMPONENTS" (screen title, 45 units) 475 (the mock in Firefox,
    // with the game's Harmonique Display). The placeholders' serif has other widths: there, the em rule itself is checked
    set_size(2400, 2520, 1.25f);
    float wp = 0, wd = 0, wt = 0, imgui_w = 0, em = 0;
    frame([&] {
        float h = 0;
        T()->text_size(KILN_TEXT_STYLE_UI_BODY, KilnStr{"Primary button", 14}, 25, &wp, &h);
        T()->text_size(KILN_TEXT_STYLE_UI_BODY, KilnStr{"Destructive button", 18}, 25, &wd, &h);
        T()->text_size(KILN_TEXT_STYLE_UI_SCREEN_TITLE, KilnStr{"Default components", 18}, 45, &wt, &h);
        // the face the text was drawn with: the game's (or the placeholders' serif), else the overlay's default font (a
        // runner with no serif fonts: ImGui's own)
        ImFont* f = kui::style_font(KILN_UI_FONT_GAME);
        if (!f) f = ImGui::GetIO().Fonts->Fonts.Size ? ImGui::GetIO().Fonts->Fonts[0] : nullptr;
        if (f) {
            em = kui::font_em(f);
            imgui_w = f->CalcTextSizeA(25, FLT_MAX, 0, "Primary button").x;
        }
    });
    char what[160];
    std::snprintf(what, sizeof what, "UI scale 1 at plate 13's size (%.3f)", S());
    req(std::fabs(S() - 1) < 1e-3f, what);
    if (G().source == "game") {
        // text_size is the advance (the ink plus the side bearings: 1-3 px here); ImGui draws without the font's kerning
        // (GPOS), which the browser applies: tight capital pairs make the plate's title about 2 % narrower
        auto near_px = [&](float got, float want, float tolerance, const char* s) {
            char b[160];
            std::snprintf(b, sizeof b, "%s: %.1f px, the plate %.0f (within %.0f %%)", s, got, want, tolerance * 100);
            req(std::fabs(got / want - 1) <= tolerance, b);
        };
        near_px(wp, 167, 0.03f, "\"Primary button\" in body text at 25 units");
        near_px(wd, 208, 0.03f, "\"Destructive button\"");
        near_px(wt, 476, 0.045f, "\"DEFAULT COMPONENTS\" in the screen title at 45 units");
        std::snprintf(what, sizeof what, "Harmonique Display is 1.2 ems tall (%.3f)", em);
        req(std::fabs(em - 1.2f) < 0.01f, what);
    } else {
        std::snprintf(what, sizeof what, "body text is the font's em, not its height (%.1f = %.1f x %.3f)", wp, imgui_w, em);
        req(em > 0 && std::fabs(wp / (imgui_w * em) - 1) < 0.02f, what);
    }
    // the game's own text styles (kiln.render's text_styled) are sized by the em too: the game's hint bar at 1920x1080
    // (Steam shot 20261113004119_1.jpg, the inventory) measures "Close" 55 px and "Show Tutorial" 145 px of ink in its
    // regular 24-unit text; the hint style (menu.buttonHint, regular) at 24 units must match within 7 % and 5 %: an advance
    // width is the ink plus the side bearings (2 to 3 px here, much of a short word), and the game kerns ("To"), ImGui does not. At the font's height
    // (the old sizing) they would be 48.8 and 125.9 px, 11 % and 13 % short. The placeholders check the em rule again.
    set_size(1920, 1080, 1);
    float gc = 0, gs = 0, gplain = 0, gem = 0;
    KilnResult grc = KILN_ERR_NOT_FOUND;
    frame([&] {
        float h = 0;
        grc = kui::styled_text(nullptr, KILN_TEXT_STYLE_HINT, 0, 0, "Close", 5, 24, 0, &gc, &h);
        kui::styled_text(nullptr, KILN_TEXT_STYLE_HINT, 0, 0, "Show Tutorial", 13, 24, 0, &gs, &h);
        ImFont* f = kui::style_font(KILN_UI_FONT_GAME);
        if (!f) f = ImGui::GetIO().Fonts->Fonts.Size ? ImGui::GetIO().Fonts->Fonts[0] : nullptr;
        if (f) {
            gem = kui::font_em(f);
            gplain = f->CalcTextSizeA(24, FLT_MAX, 0, "Close").x;
        }
    });
    if (G().source == "game") {
        req(grc == KILN_OK, "the game's text styles were read from its configuration");
        std::snprintf(what, sizeof what, "game style \"Close\" at 24 units: %.1f px, the game draws 55 (within 7 %%)", gc);
        req(std::fabs(gc / 55 - 1) <= 0.07f && gc >= 55, what);
        std::snprintf(what, sizeof what, "game style \"Show Tutorial\": %.1f px, the game 145 (within 5 %%)", gs);
        req(std::fabs(gs / 145 - 1) <= 0.05f, what);
    } else if (grc == KILN_OK) {
        std::snprintf(what, sizeof what, "game style text is the font's em (%.1f = %.1f x %.3f)", gc, gplain, gem);
        req(std::fabs(gc / (gplain * gem) - 1) < 0.02f, what);
    }
    widgets_check(req);  // kiln.ui.widgets (scene_components.h)
    chrome_check(req);   // kiln.ui.chrome's windows against what a callback leaves open (scenes_chrome.inl)
    chrome_scale_check(req);  // a game-look window's one scale: panels a page sizes fill their rectangles (scenes_chrome.inl)
    set_size(1920, 1080, 1);
    widgets_look_check(req);  // kiln.ui.widgets' panel, list and drop-down the same in every look (scene_components.h)
    fail += check_library();
    return fail;
}

}  // namespace

int main(int argc, char** argv) {
    std::string out, game_data, scene_name;
    std::vector<std::pair<int, int>> sizes;
    float text_scale = 1.0f, game_ui_scale = 1.0f;
    bool paths = false, do_check = false;
    for (int i = 1; i < argc; ++i) {
        const std::string a = argv[i];
        auto next = [&]() -> std::string { return i + 1 < argc ? argv[++i] : ""; };
        if (a == "--out") out = next();
        else if (a == "--game-data") game_data = next();
        else if (a == "--scene") scene_name = next();
        else if (a == "--size") {
            int w = 0, h = 0;
            if (std::sscanf(next().c_str(), "%dx%d", &w, &h) == 2 && w > 0 && h > 0) sizes.push_back({w, h});
        } else if (a == "--player-scale") g_player_scale = std::stof(next());
        else if (a == "--text-scale") text_scale = std::stof(next());
        else if (a == "--game-ui-scale") game_ui_scale = std::stof(next());
        else if (a == "--paths") paths = true;
        else if (a == "--check") do_check = true;
        else if (a == "--quiet") kui::g_quiet = true;
        else {
            std::fprintf(stderr, "unknown argument %s\n", a.c_str());
            return 2;
        }
    }
    if (paths) {
        for (const auto& p : art_paths()) std::printf("art %s\n", p.c_str());
        for (const auto& p : sound_paths()) std::printf("sound %s\n", p.c_str());
        std::printf("prefix inputAssets\n");  // the extractor takes every texture below it (mouse hints, key legends too)
        return 0;
    }
    if (game_data.empty() || !load_game(game_data)) load_placeholders(art_paths(), sound_paths());
    if (do_check) add_check_fields();
    std::fprintf(stderr, "harness: game data from %s (%zu textures)\n", G().source.c_str(), G().textures.size());
    install_api();
    setup_imgui();
    KilnUiLook look{};
    look.size = sizeof look;
    look.look = KILN_UI_LOOK_GAME;
    look.opacity = 1;
    look.scale = g_player_scale;
    look.background = 0.55f;
    kui::look_set(&look);
    KilnUiThemePlayer p{};
    p.size = sizeof p;
    p.text_scale = text_scale;
    p.sounds = 1;
    T()->set_player(&p);
    kui::style_apply_base(g_player_scale);
    if (do_check) {
        const int fail = check();
        std::printf("harness check (%s): %s\n", G().source.c_str(), fail ? "FAILED" : "passed");
        finish(fail ? 1 : 0);
    }
    if (out.empty()) {
        std::fprintf(stderr, "--out DIR is needed\n");
        return 2;
    }
    if (sizes.empty()) sizes = {{1920, 1080}};
    T()->preload();
    for (const auto& [w, h] : sizes)
        for (const Scene& sc : kScenes) {
            if (!scene_name.empty() && scene_name != sc.name) continue;
            set_size(w, h, game_ui_scale);
            render(sc.draw);
            char name[256];
            std::snprintf(name, sizeof name, "%s/%s-%dx%d%s.png", out.c_str(), sc.name, w, h, G().source == "game" ? "" : "-placeholders");
            if (!write_png(name, g_pic.w, g_pic.h, g_pic.px.data())) {
                std::fprintf(stderr, "harness: cannot write %s\n", name);
                return 1;
            }
            std::printf("%s\n", name);
        }
    finish(0);
}
