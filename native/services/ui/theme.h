// SPDX-License-Identifier: MIT
// kiln.ui.theme's internals shared by theme.cpp (the service: tokens, look, drawing, sounds), game_art.cpp (the game's
// UI configuration: art and sound events), ui_scale.cpp (the game's canvas), style.cpp (fonts and the style stack it
// keeps) and render.cpp (styled text). The ABI: native/core/abi/services/kiln_ui_theme.h.
#pragma once
#include <cstddef>
#include <cstdint>

#include "kiln_api.h"
#include "services/kiln_types.h"
#include "services/kiln_ui_theme.h"

struct ImFont;
struct ImGuiStyle;
struct ImDrawList;
struct ImTextureRef;

namespace kui {

// ---- theme.cpp ----
const KilnUiThemeApi* theme_table();
// The family KILN_UI_PAD_CURRENT means: the player's glyph setting (kiln.ui.widgets' KILN_UI_PAD_GLYPHS_XBOX..SWITCH, the
// same values), set by its set_glyphs and the input latch. Nothing detects the controller's family yet: Automatic and
// "not set" are Xbox. Any thread.
void theme_set_pad_family(uint32_t family);
KilnUiTokens theme_tokens_now();            // the tokens in effect (render thread inside a frame: with the overrides)
// Pixels per UI unit of the game-look UI now (render thread): kiln.ui.theme's scale (theme_game_unit_pixels), or inside a
// game-look window that does not follow the game's UI scale ("Match the game's UI scale" off), the window's own scale
// (window_skin.h unit_in_window; since 0.2.0-dev.32.17). What the widgets, Kiln's type styles and push_look draw at.
float theme_unit_pixels();
// kiln.ui.theme's scale (KilnUiScale.scale for the overlay's size): the game's pixels per unit times Kiln's Size. Render
// thread. The game look is built at it (window_skin.cpp skin_game_look).
float theme_game_unit_pixels();
// Dear ImGui's style from tokens at `scale` pixels per UI unit (push_look's; the harness draws with it too). `em`: the
// font's height in ems (font_metrics.h; ImGui sizes by height, the design by the em), 1 when unknown.
void theme_make_style(const KilnUiTokens& t, float scale, float em, ImGuiStyle& st);
// The software cursor Kiln menus draw follows the look's `scale`, at least 1 (style.cpp): ImGui's ScaleAllSizes
// truncates it (0 below scale 1, since 0.2.0-dev.32.16 kept at 1; and 1 at a 4K screen's 1.5, since 0.2.0-dev.32.17 1.5).
void keep_cursor(ImGuiStyle& st, float scale);
// (font_em, a font's height in ems: font_metrics.h, after imgui.h)
// An image's nine pieces (or one stretched piece) on `d` (null: counted only); quads (may be null): how many.
KilnResult theme_draw_nine(ImDrawList* d, const ImTextureRef& tex, float iw, float ih, const KilnUiNineSlice& s, int* quads);

// ---- ui_scale.cpp ----
void scale_after_frame(uintptr_t sys10, uint64_t frame);  // the game's UI thread, after each UI frame (game.cpp)
KilnUiScale scale_now(float overlay_w, float overlay_h, float text_scale);  // any thread

// ---- game_art.cpp ----
// The art or sound of a path (an art field: its texture and border; a sound field: its GUID). Any thread; the first ask
// of a path starts the read on game_art's worker.
KilnResult art_lookup(const char* path, size_t len, KilnUiArt* out);
bool sound_guid(uint32_t sound, uint8_t guid[16]);  // false: not (yet) known; the first ask starts the read
void art_preload();
void art_exit();  // orderly service exit only, never the render thread
bool art_border(KilnHandle image, float border[4]);  // the configuration's border of an art image (false: not art, or none)
void art_status(KilnUiThemeStatus* out);

// ---- style.cpp (additions for the theme) ----
// The game's font of a KILN_UI_FONT_* (null: not loaded yet; asks for it); render thread.
ImFont* style_font(uint32_t font);
// Pushes a style on style.cpp's look stack (popped by style_pop, cleared by style_frame_end) with `font` at
// `font_size_base` (0: the current size) and `roles` (16, KILN_UI_ROLE_*) as look_info's palette. Inside a frame.
void style_push_custom(const ImGuiStyle& st, ImFont* font, float font_size_base, const uint32_t roles[16]);
// The offset of a dotted field path below a reflected type (style.cpp's field_offset: own fields, then base classes).
bool bundle_field_offset(const KilnTypesApi* tp, const KilnType* type, const char* path, uint64_t* out);
// Bits 1 << KILN_UI_FACE_*: the game's faces loaded into the overlay's font atlas.
uint32_t style_game_faces();

// ---- render.cpp (addition): a kiln.render text style drawn on `d` (null: measured only); w, h may be null ----
KilnResult styled_text(ImDrawList* d, uint32_t style, float x, float y, const char* text, size_t len, float size_units,
                       uint32_t flags, float* w, float* h);

}  // namespace kui
