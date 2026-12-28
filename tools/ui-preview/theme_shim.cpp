// SPDX-License-Identifier: MIT
// The UI preview's kiln.ui.theme, kiln.ui.widgets and kiln.ui.chrome (tools/ui-preview/README.md "Plates"): the real
// services (native/services/ui/theme.cpp, game_art.cpp, ui_scale.cpp, render.cpp's styled text, and the widget set's
// widgets*.cpp and the window chrome's window_skin.cpp when the tree has them) linked into the preview shim, over the offline render harness's stand-in for the game
// (native/services/ui/tests/render_harness/fake_game.h and placeholders.h, used as they are, not copied): kiln.types,
// kiln.assets (the UI configuration, the UI font resource, the art's textures decoded as kiln.assets does) and kiln.audio
// from the local game's data that game_ui_data.py read outside the tree, or from the harness's neutral placeholders when
// the game is not installed. The game UI system's canvas (the one UI scale) is the canvas the game makes for the preview's
// window size, fed before every frame as game.cpp does after each game UI frame.
//
// shim.cpp asks kiln_preview_theme_service() first in its k_service, calls kiln_preview_theme_frame() before each frame
// and kiln_preview_theme_backdrop() before it rasterises; everything else is here. Exports (C): kiln_preview_theme_data,
// kiln_preview_theme_service, kiln_preview_service, kiln_preview_theme_frame, kiln_preview_theme_backdrop,
// kiln_preview_theme_ready, kiln_preview_theme_status, kiln_preview_theme_paths, kiln_preview_input, kiln_preview_pad.
// Also the preview's own input.cpp functions the widget set calls (kui::input_widgets_input, kui::input_set_glyphs).
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <map>
#include <mutex>
#include <string>
#include <vector>

#include "character_preview.h"
#include "faces.h"
#include "frame_stages.h"
#include "fake_game.h"
#include "game_art.h"
#include "gpu_frames.h"
#include "imgui.h"
#include "mesh_draw.h"
#include "model_colors.h"
#include "overlay.h"
#include "placeholders.h"
#include "render_texture.h"
#include "scene_surface.h"
#include "services/kiln_ui.h"
#include "services/kiln_ui_theme.h"
#include "terrain_region.h"
#include "theme.h"
#include "ui.h"

#if __has_include("services/kiln_ui_widgets.h")
#include "services/kiln_ui_widgets.h"
#define PREVIEW_HAS_WIDGETS_HEADER 1
namespace kui {
// lane B1's kiln.ui.widgets table (native/services/ui/widgets*.cpp); weak, so the preview links before it exists: null
// then, and every widget scene says "not implemented"
const KilnUiWidgetsApi* widgets_table() __attribute__((weak));
// widgets.h's plate-13 specimens (widgets_core.cpp): the next widget drawn as if hovered, pressed or focused, and a
// drop-down with its list in place (also disabled or in error, which input cannot open)
enum class Specimen : int;
void widgets_specimen(Specimen s, bool open) __attribute__((weak));
}  // namespace kui
#endif
#if __has_include("services/kiln_ui_chrome.h")
#include "services/kiln_ui_chrome.h"
#define PREVIEW_HAS_CHROME_HEADER 1
#if __has_include("window_skin.h")
#include "window_skin.h"  // kToneArt: the notices' tone icons, read with the rest of the art
#define PREVIEW_HAS_TONE_ART 1
#endif
namespace kui {
// lane B4's kiln.ui.chrome table (native/services/ui/window_skin.cpp, which style.cpp's game look links in); weak, so a
// tree without it still links: null then, and Kiln.Ui draws its windows, toasts and HUD lines as before
const KilnUiChromeApi* chrome_table() __attribute__((weak));
}  // namespace kui
#endif
#if __has_include("input_device.h")
#include "input_device.h"  // the input snapshot's rules (device, glyph family), shared with input.cpp
#define PREVIEW_HAS_INPUT_DEVICE 1
#endif

// ---- the parts of kiln.ui the theme's files call that live in ui.cpp, vk.cpp and outline.cpp in the game ----
namespace kui {
std::atomic<bool> g_overlay_failed{false};
uint64_t vk_presents() { return 0; }  // the offline renderer never presents a Vulkan frame
void vk_extent(uint32_t* w, uint32_t* h) {
    const ImVec2 s = ImGui::GetCurrentContext() ? ImGui::GetIO().DisplaySize : ImVec2(0, 0);
    *w = static_cast<uint32_t>(s.x);
    *h = static_cast<uint32_t>(s.y);
}
void vk_status(KilnUiStatus* out) {
    uint32_t w = 0, h = 0;
    vk_extent(&w, &h);
    out->width = w;
    out->height = h;
}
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
// character_preview.cpp (kiln.preview; Vulkan/game glue, left out here): style.cpp's image draw asks it for a
// character preview's texture. No character previews exist in the offline preview.
bool preview_texture(KilnHandle, uint64_t* tex_id) {
    if (tex_id) *tex_id = 0;
    return false;
}
// render_texture.cpp (kiln.render v6; Vulkan glue, left out here): style.cpp's image draw and render.cpp's table ask
// for render textures. None exist in the offline preview.
namespace rtex {
bool texture_sample(KilnHandle, uint64_t* tex_id) {
    if (tex_id) *tex_id = 0;
    return false;
}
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
// faces.cpp (kiln.render v7; Vulkan glue, left out here): render.cpp's table names its members.
namespace faces {
KilnResult KILN_CALL create(KilnOwner, const KilnRenderFaceBatch*, const KilnRenderFace*, uint32_t, KilnHandle*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL set(KilnHandle, const KilnRenderFace*, uint32_t) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL options(KilnHandle, const KilnRenderFaceBatch*) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL info(KilnHandle, KilnRenderFaceInfo*) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL release(KilnHandle) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL clear(KilnOwner) { return KILN_OK; }
KilnResult KILN_CALL status(KilnRenderFacesStatus*) { return KILN_ERR_UNAVAILABLE; }
}  // namespace faces
// scene_surface.cpp (kiln.render scene surfaces; Vulkan glue, left out here): render.cpp's table names its members.
namespace scene {
KilnResult KILN_CALL create(KilnOwner, const KilnRenderSurface*, KilnHandle*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL info(KilnHandle, KilnRenderSurfaceInfo*) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL release(KilnHandle) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL clear(KilnOwner) { return KILN_OK; }
KilnResult KILN_CALL status(KilnRenderSurfaceStatus*) { return KILN_ERR_UNAVAILABLE; }
}  // namespace scene
// mesh_glow.cpp (kiln.render held-weapon mesh glow, 0.2.0-dev.33.10, kiln#325; game hooks, left out here):
// render.cpp's table names its members, and its owner cleanup calls clear_owner.
namespace mglow {
KilnResult KILN_CALL set(KilnOwner, const KilnRenderGlow*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL clear(KilnOwner, KilnEntity) { return KILN_OK; }
KilnResult KILN_CALL clear_owner(KilnOwner) { return KILN_OK; }
KilnResult KILN_CALL status(KilnRenderGlowStatus*) { return KILN_ERR_UNAVAILABLE; }
}  // namespace mglow
// overlay.cpp (kiln.render's whole-character overlays, 1.0; Vulkan and game glue, left out here): render.cpp's table names its members,
// and its owner cleanup calls clear_owner.
namespace overlay {
KilnResult KILN_CALL image_create(KilnOwner, const void*, size_t, uint64_t*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL image_destroy(KilnOwner, uint64_t) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL set(KilnOwner, KilnEntity, const KilnRenderOverlayLayer*, uint32_t) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL clear_owner(KilnOwner) { return KILN_OK; }
KilnResult KILN_CALL status(KilnRenderOverlayStatus*) { return KILN_ERR_UNAVAILABLE; }
}  // namespace overlay
// model_colors.cpp (kiln.render's colours and glow of one entity's model, 0.2.0-dev.33.28; game hooks, left out here): render.cpp's table
// names its members, and its owner cleanup calls clear_owner.
namespace mcolor {
KilnResult KILN_CALL set(KilnOwner, const KilnRenderModelColors*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL clear(KilnOwner, KilnEntity, uint32_t) { return KILN_OK; }
KilnResult KILN_CALL clear_owner(KilnOwner) { return KILN_OK; }
KilnResult KILN_CALL status(KilnRenderModelColorsStatus*) { return KILN_ERR_UNAVAILABLE; }
}  // namespace mcolor
// gpu_frames.cpp (kiln.render v8; game GPU frame clock, left out here): render.cpp's table names its member.
namespace gpu_frames {
KilnResult KILN_CALL query(KilnRenderGpuFrames*) { return KILN_ERR_UNAVAILABLE; }
}  // namespace gpu_frames
}  // namespace kui

// ---- input.cpp's kiln.ui.widgets input (Win32 messages and the XInput hooks in the game): the preview's own ----
// The device and pad glyph family the plate asks for, digital buttons held by injected ImGui events,
// sticks and triggers at rest, LIVE from the first frame (in game: once the input layer latched a frame), TEXT_ACTIVE
// while an ImGui text field has the keyboard. The snapshot is built by input_device.h's fill(), as input.cpp builds it.
// render.cpp's table also names the frame's stages, probes, meshes, pictures and terrain records: none of them is drawn here
namespace kui::stages {
KilnResult KILN_CALL watch(KilnOwner, uint32_t, KilnHandle*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL read(KilnOwner, KilnHandle, KilnRenderStages*) { return KILN_ERR_UNAVAILABLE; }
void retire(KilnOwner) {}
void invalidate(uint32_t) {}
}  // namespace kui::stages
namespace kui::scene {
KilnResult KILN_CALL probe(KilnOwner, const KilnRenderSurface*, KilnHandle*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL probe_read(KilnOwner, KilnHandle, KilnRenderProbe*) { return KILN_ERR_UNAVAILABLE; }
}  // namespace kui::scene
namespace kui::mesh {
KilnResult KILN_CALL submit(KilnOwner, KilnHandle, const KilnRenderMesh*, KilnHandle*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL read(KilnOwner, KilnHandle, KilnRenderMeshState*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL material(KilnOwner, KilnHandle, KilnRenderMaterial*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL texture(KilnOwner, KilnHandle, KilnHandle, KilnRenderMeshTexture*) { return KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL texture_read(KilnOwner, KilnHandle, KilnRenderMeshTexture*) { return KILN_ERR_NOT_FOUND; }
}  // namespace kui::mesh
namespace kui::work_time {
KilnResult KILN_CALL read(KilnHandle, KilnRenderWork*) { return KILN_ERR_UNAVAILABLE; }
}  // namespace kui::work_time
namespace kui::wview {
KilnResult KILN_CALL query(KilnRenderViews*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL view_set(KilnOwner, KilnHandle, const KilnRenderView*, KilnHandle*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL view_read(KilnOwner, KilnHandle, KilnRenderViewState*) { return KILN_ERR_UNAVAILABLE; }
void views_retire(KilnOwner) {}
}  // namespace kui::wview
namespace kui::rtex {
KilnResult KILN_CALL texture_photo(KilnOwner, KilnHandle, const KilnRenderCapture*, KilnRenderPhoto*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL camera_photo(KilnOwner, KilnHandle, const KilnCameraPhotoRequest*, KilnCameraPhoto*) { return KILN_ERR_UNAVAILABLE; }
}  // namespace kui::rtex
namespace kui::region {
KilnResult KILN_CALL request(KilnOwner, KilnHandle, const KilnTerrainRequest*, KilnHandle*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL read(KilnOwner, KilnHandle, KilnTerrainSnapshot*, uint8_t*, size_t) { return KILN_ERR_UNAVAILABLE; }
void retire(KilnOwner) {}
}  // namespace kui::region

namespace kui {
// theme.h (dev32/ui-foundation 6d5db510): the family KILN_UI_PAD_CURRENT draws. Weak: a tree without it still links.
void theme_set_pad_family(uint32_t family) __attribute__((weak));
}  // namespace kui
namespace {
uint32_t g_input_device = 0;   // KILN_UI_DEVICE_KEYBOARD (1: _GAMEPAD)
uint32_t g_glyph_setting = 0;  // the glyph setting: 0 Auto, 1 Xbox, 2 PlayStation, 3 Switch (the header's names changed)

// The pad art the theme draws for KILN_UI_PAD_CURRENT follows the family the hints draw: the setting, Auto = Xbox (no
// game here to detect the controller style).
void preview_pad_family() {
    if (kui::theme_set_pad_family) kui::theme_set_pad_family(g_glyph_setting >= 1 && g_glyph_setting <= 3 ? g_glyph_setting : 1);
}
}  // namespace
#ifdef PREVIEW_HAS_INPUT_DEVICE
namespace {
struct PadKey {
    uint16_t mask;
    ImGuiKey key;
    ImGuiKey keyboard = ImGuiKey_None;  // navigation checks may inject only these directions, confirm and back
};
constexpr PadKey kPadKeys[] = {
    {kui::device::kUp, ImGuiKey_GamepadDpadUp, ImGuiKey_UpArrow},
    {kui::device::kDown, ImGuiKey_GamepadDpadDown, ImGuiKey_DownArrow},
    {kui::device::kLeft, ImGuiKey_GamepadDpadLeft, ImGuiKey_LeftArrow},
    {kui::device::kRight, ImGuiKey_GamepadDpadRight, ImGuiKey_RightArrow},
    {kui::device::kA, ImGuiKey_GamepadFaceDown, ImGuiKey_Enter},
    {kui::device::kB, ImGuiKey_GamepadFaceRight, ImGuiKey_Escape},
    {kui::device::kX, ImGuiKey_GamepadFaceLeft}, {kui::device::kY, ImGuiKey_GamepadFaceUp}, {kui::device::kStart, ImGuiKey_GamepadStart},
    {kui::device::kBack, ImGuiKey_GamepadBack}, {kui::device::kL3, ImGuiKey_GamepadL3},
    {kui::device::kR3, ImGuiKey_GamepadR3}, {kui::device::kLB, ImGuiKey_GamepadL1},
    {kui::device::kRB, ImGuiKey_GamepadR1},
};
}  // namespace
namespace kui {
KilnResult input_widgets_input(KilnUiWidgetsInput* out) {
    if (!out || out->size < sizeof(KilnUiWidgetsInput)) return KILN_ERR_INVALID_ARGUMENT;
    device::Facts f;
    f.device = g_input_device;
    f.glyph_setting = g_glyph_setting;
    f.detected = 0;  // Auto: no game to ask for its controller style, so the setting, else Xbox
    f.flags = KILN_UI_INPUT_LIVE | (g_input_device == 1 ? uint32_t{KILN_UI_INPUT_PAD_CONNECTED} : 0u);
    if (ImGui::GetCurrentContext()) {
        if (ImGui::GetIO().WantTextInput) f.flags |= KILN_UI_INPUT_TEXT_ACTIVE;
        if (g_input_device == KILN_UI_DEVICE_GAMEPAD)
            for (const auto& k : kPadKeys)
                if (ImGui::IsKeyDown(k.key)) f.pad.buttons |= k.mask;
    }
    f.frame = ImGui::GetCurrentContext() ? static_cast<uint64_t>(ImGui::GetFrameCount()) : 0;
    f.device_frame = f.frame ? 1 : 0;
    device::fill(f, out);
    return KILN_OK;
}
KilnResult input_set_glyphs(uint32_t family) {
    if (!device::valid_setting(family)) return KILN_ERR_INVALID_ARGUMENT;
    g_glyph_setting = family;
    preview_pad_family();
    return KILN_OK;
}
}  // namespace kui
#endif

namespace {
using namespace harness;

bool g_on = false;  // kiln_preview_theme_data was called: the harness's game stands in for kiln.types / assets / audio
KilnTypesApi g_types{};
KilnAssetsApi g_assets{};
KilnAudioApi g_audio{};
constexpr int64_t kFrameArg = 0x10;  // GameUiFrame gets the UI system + 0x10 (docs/re/game-ui.md)
uint64_t g_ui_frame = 0;
bool g_preloaded = false;

// The configuration fields the theme reads: Kiln's art names, and every controller glyph of every family (pad_glyph; the
// hint bars draw them), as the harness asks them. Without the glyphs here, a no-game run's placeholder configuration
// lacked the shoulders, the d-pad and the sticks, and the hint bar drew its art-missing circles for them.
// ... and the pictures the plate scenes ask for by path (plate 13's card: the mock's tile_bases)
const char* const kSceneArt[] = {"menu.menuTiles.bases.texture"};
// ... plate 10's HUD line icon, and (extra_art) the notices' tone icons when the tree has kiln.ui.chrome (window_skin.h
// kToneArt, as the harness asks them)
const char* const kExtraArt[] = {
    "icons.baseInfo.iconFlameAltar",  // plate 10's HUD line icon (Kiln.Ui.Preview/PlatesChrome.cs)
};

std::vector<std::string> extra_art() {
    std::vector<std::string> v(std::begin(kExtraArt), std::end(kExtraArt));
#ifdef PREVIEW_HAS_TONE_ART
    v.insert(v.end(), std::begin(kui::skin::kToneArt), std::end(kui::skin::kToneArt));
#endif
    return v;
}

std::vector<std::string> art_paths() {
    std::vector<std::string> v(std::begin(kui::art::kArtPaths), std::end(kui::art::kArtPaths));
    v.insert(v.end(), std::begin(kSceneArt), std::end(kSceneArt));
    for (uint32_t f = KILN_UI_PAD_XBOX; f <= KILN_UI_PAD_FAMILY_COUNT; ++f)
        for (uint32_t b = 0; b < KILN_UI_PAD_BUTTON_COUNT; ++b) v.emplace_back(kui::art::pad_path(f, b));
    for (const std::string& p : extra_art()) v.push_back(p);
    return v;
}
std::vector<std::string> sound_paths() { return {std::begin(kui::art::kSoundPaths), std::end(kui::art::kSoundPaths)}; }

// The folders of the configuration whose every texture game_ui_data.py extracts ("prefix" lines), so art the code asks for
// by path (art_path: the shell's rail and header icons, the pages' pictures, the pad glyphs of every family) is there to
// serve, not only the names listed above: the game's icons and its input art.
const char* const kArtPrefixes[] = {"icons", "inputAssets", "menu.menuTiles"};  // menu.menuTiles: the Server page's world picture (C4)

// Every path the drawn code asked for through the table's art_path, with the last state it answered: what never became
// READY is listed in each plate's status.json ("art_unresolved"), so a missed request is never silent.
std::mutex g_asked_mu;
std::map<std::string, uint32_t, std::less<>> g_asked;
KilnUiThemeApi g_theme{};

KilnResult KILN_CALL recorded_art_path(KilnStr path, KilnUiArt* out) {
    const KilnResult r = kui::theme_table()->art_path(path, out);
    if (path.ptr && path.len && out && out->size >= sizeof(KilnUiArt)) {
        const uint32_t state = r == KILN_OK ? out->state : uint32_t{KILN_UI_ART_MISSING};
        const std::string_view p(path.ptr, path.len);
        std::lock_guard<std::mutex> lk(g_asked_mu);
        if (auto it = g_asked.find(p); it != g_asked.end()) it->second = state;
        else g_asked.emplace(std::string(p), state);
    }
    return r;
}

// kiln.ui.theme as the drawn code gets it: the real table, its art_path recorded.
const KilnUiThemeApi* theme_served() {
    if (!g_theme.header.size) {
        g_theme = *kui::theme_table();
        g_theme.art_path = &recorded_art_path;
    }
    return &g_theme;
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

const void* widgets() {
#ifdef PREVIEW_HAS_WIDGETS_HEADER
    return kui::widgets_table ? kui::widgets_table() : nullptr;
#else
    return nullptr;
#endif
}

}  // namespace

extern "C" {

// The game data for the theme (before kiln_preview_open): `dir` is game_ui_data.py's folder (the local game's UI
// configuration, reflection, textures and fonts), null or unreadable: the harness's placeholders. 1: the game's, 0: the
// placeholders.
__attribute__((visibility("default"))) int kiln_preview_theme_data(const char* dir) {
    const bool game = dir && *dir && load_game(dir);
    if (!game) load_placeholders(art_paths(), sound_paths());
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
    g_on = true;
    return game ? 1 : 0;
}

// shim.cpp's k_service asks here first: kiln.ui.theme, kiln.ui.widgets and kiln.ui.chrome always (the real tables), and
// with the theme's game data in (kiln_preview_theme_data) the harness's kiln.types, kiln.assets and kiln.audio. Null: not
// one of these.
__attribute__((visibility("default"))) const void* kiln_preview_theme_service(KilnStr name) {
    const std::string_view n(name.ptr, name.len);
    if (n == KILN_UI_THEME_SERVICE) return theme_served();
#ifdef PREVIEW_HAS_WIDGETS_HEADER
    if (n == KILN_UI_WIDGETS_SERVICE) return widgets();
#endif
#ifdef PREVIEW_HAS_CHROME_HEADER
    if (n == KILN_UI_CHROME_SERVICE) return kui::chrome_table ? kui::chrome_table() : nullptr;
#endif
    if (!g_on) return nullptr;
    if (n == KILN_ASSETS_SERVICE) return &g_assets;
    if (n == KILN_TYPES_SERVICE) return G().types.empty() ? nullptr : &g_types;
    if (n == KILN_AUDIO_SERVICE) return &g_audio;
    return nullptr;
}

// Navigation checks use the same PadButtons bits for both devices. Keep ImGui's key numbers in C++.
__attribute__((visibility("default"))) int kiln_preview_nav_key(uint32_t button, int pad) {
#ifdef PREVIEW_HAS_INPUT_DEVICE
    for (const auto& k : kPadKeys)
        if (k.mask == button && k.keyboard != ImGuiKey_None) return pad ? k.key : k.keyboard;
#endif
    return ImGuiKey_None;
}

// The input the widgets see (input_widgets_input above): device 0 keyboard and mouse, 1 gamepad; glyph setting 0 Auto
// (resolves to Xbox), 1 Xbox, 2 PlayStation, 3 Switch. 0: set; 1: not a device or family (nothing changed).
__attribute__((visibility("default"))) int kiln_preview_input(uint32_t device, uint32_t glyph_setting) {
    if (device > 1 || glyph_setting > 3) return 1;
    g_input_device = device;
    g_glyph_setting = glyph_setting;
    preview_pad_family();
    return 0;
}

// The same as kiln_preview_input(on ? gamepad : keyboard, the glyph setting as it is): lane C2's scene asks for a pad by
// this name (dev32/ui-c2's PlatesMods.cs, through TryGetExport).
__attribute__((visibility("default"))) void kiln_preview_pad(int on) { g_input_device = on ? 1 : 0; }

// The next kiln.ui.widgets widget drawn as a plate-13 specimen (widgets.h widgets_specimen): state 0 none, 1 hover,
// 2 pressed, 3 focused; open: a drop-down with its list in place. 0: set; 1: no widget set or not a state.
__attribute__((visibility("default"))) int kiln_preview_widgets_specimen(int state, int open) {
#ifdef PREVIEW_HAS_WIDGETS_HEADER
    if (!kui::widgets_specimen || state < 0 || state > 3) return 1;
    kui::widgets_specimen(static_cast<kui::Specimen>(state), open != 0);
    return 0;
#else
    (void)state, (void)open;
    return 1;
#endif
}

const void* kiln_preview_glyphs();  // shim.cpp

// The same by a C string, for the managed side (Kiln.Ui.Preview's backend answers Services.Get with it).
__attribute__((visibility("default"))) const void* kiln_preview_service(const char* name) {
    if (name && !std::strcmp(name, "kiln.internal.ui.glyphs")) return kiln_preview_glyphs();
    return name ? kiln_preview_theme_service(KilnStr{name, std::strlen(name)}) : nullptr;
}

// Before every frame (shim.cpp's kiln_preview_frame, after it set the display size): the game's UI frame, as game.cpp's
// after_frame hands the UI system to ui_scale.cpp; its canvas is the one the game makes for this window at UI scale 1.
__attribute__((visibility("default"))) void kiln_preview_theme_frame() {
    if (!g_on || !ImGui::GetCurrentContext()) return;
    if (kui::g_api && !kui::g_api->constant) const_cast<KilnApi*>(kui::g_api)->constant = &k_constant;  // the shim's KilnApi
    if (!g_preloaded) {
        g_preloaded = true;
        preview_pad_family();
        kui::theme_table()->preload();
        for (uint32_t b = 0; b < KILN_UI_PAD_BUTTON_COUNT; ++b) {  // the hint bars' glyphs: the first ask starts the read
            KilnUiArt a{};
            a.size = sizeof a;
            kui::theme_table()->pad_glyph(KILN_UI_PAD_CURRENT, b, &a);
        }
        for (const char* p : kSceneArt) {
            KilnUiArt a{};
            a.size = sizeof a;
            kui::theme_table()->art_path(KilnStr{p, std::strlen(p)}, &a);
        }
        for (const std::string& p : extra_art()) {  // the first ask starts the read
            KilnUiArt a{};
            a.size = sizeof a;
            kui::theme_table()->art_path(KilnStr{p.data(), p.size()}, &a);
        }
    }
    const ImVec2 s = ImGui::GetIO().DisplaySize;
    const float w = s.x, h = s.y;
    if (w <= 0 || h <= 0) return;
    auto& sys = G().sys;
    const float a = (w / h) / (1920.0f / 1080.0f);
    sys.canvas_w = 1920 * std::max(1.0f, a);
    sys.canvas_h = 1080 * std::max(1.0f, 1 / a);
    sys.vx = sys.vy = 0;
    sys.vw = w;
    sys.vh = h;
    sys.ppu = std::min(w / 1920.0f, h / 1080.0f);
    kui::scale_after_frame(reinterpret_cast<uintptr_t>(&sys) + kFrameArg, ++g_ui_frame);
}

// 1 when the theme's game data is in (the faces in the atlas, every art name resolved), as the harness waits for it.
__attribute__((visibility("default"))) int kiln_preview_theme_ready() {
    KilnUiThemeStatus st{};
    st.size = sizeof st;
    kui::theme_table()->status(&st);
    const bool fonts = (st.game_fonts & 1) || G().fonts.empty();
    bool art = st.data_state == 3 || st.art_ready + st.art_missing >= KILN_UI_ART_COUNT;
    // ... and the current family's pad glyphs (the counts above are met by Kiln's names before they are in)
    for (uint32_t b = 0; art && st.data_state != 3 && b < KILN_UI_PAD_BUTTON_COUNT; ++b) {
        KilnUiArt a{};
        a.size = sizeof a;
        art = kui::theme_table()->pad_glyph(KILN_UI_PAD_CURRENT, b, &a) != KILN_OK || a.state != KILN_UI_ART_LOADING;
    }
    for (const char* p : kSceneArt) {
        KilnUiArt a{};
        a.size = sizeof a;
        art = art && (st.data_state == 3 || kui::theme_table()->art_path(KilnStr{p, std::strlen(p)}, &a) != KILN_OK ||
                      a.state != KILN_UI_ART_LOADING);
    }
    return fonts && art ? 1 : 0;
}

// The world behind the plates (shim.cpp's rasterise asks first; 0: its own stand-in): the design's plates show the game
// dimmed and blurred behind Kiln's menu (the backdrop lane's blur), so a dark, soft, low-contrast dusk scene, the same
// for every plate. It is never scored (plates.json's regions are Kiln's surfaces), only seen through translucent ones.
__attribute__((visibility("default"))) int kiln_preview_theme_backdrop(uint8_t* rgba, int w, int h) {
    if (!g_on || !rgba || w <= 0 || h <= 0) return 0;
    for (int y = 0; y < h; ++y) {
        const float v = static_cast<float>(y) / h;
        for (int x = 0; x < w; ++x) {
            const float u = static_cast<float>(x) / w;
            float r = 34 + 14 * v + 8 * u, g = 40 + 10 * v, b = 42 + 4 * v - 6 * u;
            const float hx = u - 0.62f, hy = v - 0.45f, glow = std::exp(-(hx * hx * 6 + hy * hy * 18));
            r += 22 * glow, g += 20 * glow, b += 12 * glow;
            const float ex = std::max(std::fabs(u - 0.5f), std::fabs(v - 0.5f)) * 2;
            const float vig = 1 - 0.3f * std::clamp((ex - 0.5f) / 0.5f, 0.f, 1.f);
            uint8_t* d = rgba + (static_cast<size_t>(y) * w + x) * 4;
            d[0] = static_cast<uint8_t>(r * vig), d[1] = static_cast<uint8_t>(g * vig), d[2] = static_cast<uint8_t>(b * vig), d[3] = 255;
        }
    }
    return 1;
}

// One line about the theme's data for the report: where it came from, the art and sounds found, the faces, the widgets.
__attribute__((visibility("default"))) int kiln_preview_theme_status(char* buf, int cap) {
    KilnUiThemeStatus st{};
    st.size = sizeof st;
    kui::theme_table()->status(&st);
    const void* wt = widgets();
    // the paths asked by art_path that are not READY (valid paths are [A-Za-z0-9_.#]: nothing to escape)
    std::string unresolved;
    {
        std::lock_guard<std::mutex> lk(g_asked_mu);
        for (const auto& [p, state] : g_asked) {
            if (state == KILN_UI_ART_READY) continue;
            const char* why = state == KILN_UI_ART_LOADING ? "loading" : state == KILN_UI_ART_FAILED ? "failed" : "missing";
            unresolved += (unresolved.empty() ? "\"" : ", \"") + p + " (" + why + ")\"";
        }
    }
    return std::snprintf(buf, static_cast<size_t>(cap),
                         "{\"source\": \"%s\", \"textures\": %zu, \"data_state\": %u, \"art_ready\": %u, \"art_missing\": %u, "
                         "\"sounds_found\": %u, \"game_faces\": %u, \"widgets\": %s, \"note\": \"%s\", \"art_unresolved\": [%s]}",
                         G().source.empty() ? "none" : G().source.c_str(), G().textures.size(), st.data_state, st.art_ready,
                         st.art_missing, st.sounds_found, st.game_fonts, wt ? "true" : "false", st.note, unresolved.c_str());
}

// The configuration paths the theme asks for ("art <path>" / "sound <path>" lines, as the harness's --paths), into `file`
// for game_ui_data.py. 0: written.
__attribute__((visibility("default"))) int kiln_preview_theme_paths(const char* file) {
    std::FILE* f = file ? std::fopen(file, "w") : nullptr;
    if (!f) return 1;
    for (const auto& p : art_paths()) std::fprintf(f, "art %s\n", p.c_str());
    for (const char* p : kArtPrefixes) std::fprintf(f, "prefix %s\n", p);
    for (const auto& p : sound_paths()) std::fprintf(f, "sound %s\n", p.c_str());
    std::fclose(f);
    return 0;
}

}  // extern "C"
