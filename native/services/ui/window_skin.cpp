// SPDX-License-Identifier: MIT
// kiln.ui.chrome (native/core/abi/services/kiln_ui_chrome.h): the game look's frame around a window, and Kiln's notices and
// HUD lines as the approved design draws them (kiln-ui-mock plates 09 and 10), on kiln.ui.theme's tokens, type, art and
// sounds. Also the player's GAME look itself (style.cpp's g_game): kiln.ui.theme's token look at the scale the player
// chose (skin_game_look). The rules without ImGui are window_skin.h's.
#include <windows.h>
#ifdef _MSC_VER
#include <intrin.h>
#define KILN_SKIN_RETURN_ADDRESS() _ReturnAddress()
#else
#define KILN_SKIN_RETURN_ADDRESS() __builtin_return_address(0)
#endif

#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
#include <cstring>
#include <memory>
#include <string>
#include <string_view>
#include <unordered_map>
#include <vector>

#include "imgui.h"
#include "imgui_internal.h"
#include "font_metrics.h"
#include "game_art.h"
#include "look_palette.h"
#include "services/kiln_render.h"
#include "theme.h"
#include "theme_tokens.h"
#include "ui.h"
#include "widgets.h"
#include "window_skin.h"
#include "window_skin_mark.h"

namespace kui {
namespace {

using skin::Box;
namespace units = skin::units;

// ---- the player's choices (any thread) ----
std::atomic<bool> g_match{true};

// what the game look was last built with (render thread)
struct Built {
    float scale = 0;
    uint32_t revision = 0;
    bool match = true;
    bool done = false;
};
Built g_built;

// ---- colours ----
ImU32 u32(uint32_t rgba, float alpha = 1.0f) {
    const float a = std::clamp(look::ch(rgba, 0) * alpha, 0.0f, 255.0f);
    return IM_COL32(look::ch(rgba, 24), look::ch(rgba, 16), look::ch(rgba, 8), static_cast<int>(a + 0.5f));
}
uint32_t with_alpha(uint32_t rgba, float alpha) {
    const float a = std::clamp(look::ch(rgba, 0) * alpha, 0.0f, 255.0f);
    return (rgba & 0xffffff00u) | static_cast<uint32_t>(a + 0.5f);
}

// ---- text: a UI type style at the design's size, at `scale` pixels per unit, in a colour ----
ImVec2 text(ImDrawList* d, uint32_t style, float x, float y, std::string_view s, float units_size, float scale, uint32_t rgba,
            uint32_t flags = 0) {
    if (s.empty() || !theme::is_ui_style(style)) return ImVec2(0, 0);
    const KilnUiTokens t = theme_tokens_now();
    const int ti = theme::type_index(style);
    const float u = theme_unit_pixels();
    const float size = (units_size > 0 ? units_size : t.type[ti].size) * t.text_scale * (u > 0 && scale > 0 ? scale / u : 1.0f);
    bool pushed = false;
    if (d && rgba) {
        // the colour through a scoped token override: the style's colour becomes `rgba` for this one call
        KilnUiTokenOverride o{};
        o.size = sizeof o;
        o.color_mask = 1ull << KILN_UI_TOKEN_INK;
        o.colors[KILN_UI_TOKEN_INK] = rgba;
        o.type_mask = 1u << ti;
        o.type[ti] = t.type[ti];
        o.type[ti].color = KILN_UI_TOKEN_INK;
        pushed = theme_table()->push_tokens(&o) == KILN_OK;
    }
    float w = 0, h = 0;
    if (styled_text(d, style, x, y, s.data(), s.size(), size, flags, &w, &h) != KILN_OK && d) {
        // no styled text (no game data at all): the current font
        const float fs = size * (u > 0 ? u : 1) * font_em(ImGui::GetFont());  // by the em, as styled text (font_metrics.h)
        const ImVec2 v = ImGui::GetFont()->CalcTextSizeA(fs, FLT_MAX, 0, s.data(), s.data() + s.size());
        float px = x, py = y;
        if (flags & KILN_RENDER_TEXT_CENTER_X) px -= v.x * 0.5f;
        if (flags & KILN_RENDER_TEXT_RIGHT) px -= v.x;
        if (flags & KILN_RENDER_TEXT_CENTER_Y) py -= v.y * 0.5f;
        d->AddText(ImGui::GetFont(), fs, ImVec2(px, py), u32(rgba ? rgba : 0xffffffffu), s.data(), s.data() + s.size());
        w = v.x, h = v.y;
    }
    if (pushed) theme_table()->pop();
    return ImVec2(w, h);
}
float text_w(uint32_t style, std::string_view s, float units_size, float scale) {
    return text(nullptr, style, 0, 0, s, units_size, scale, 0).x;
}

// ---- the game's art ----
bool art(const char* path, KilnUiArt* out) {
    std::memset(out, 0, sizeof *out);
    out->size = sizeof *out;
    return art_lookup(path, std::strlen(path), out) == KILN_OK && out->state == KILN_UI_ART_READY && out->image;
}
bool nine(const KilnUiArt& a, uint32_t layer, const Box& b, float edge, uint32_t flags, uint32_t tint = 0) {
    KilnUiNineSlice d{};
    d.size = sizeof d;
    d.layer = layer;
    d.x0 = b.x0, d.y0 = b.y0, d.x1 = b.x1, d.y1 = b.y1;
    for (float& e : d.edge) e = edge;
    d.tint = tint;
    d.flags = flags;
    return theme_table()->nine_slice(a.image, &d) == KILN_OK;
}
bool image(ImDrawList* d, KilnHandle h, const Box& b, ImU32 col) {
    ImTextureRef tex;
    if (!h || !image_texture(h, &tex)) return false;
    d->AddImage(tex, ImVec2(b.x0, b.y0), ImVec2(b.x1, b.y1), ImVec2(0, 0), ImVec2(1, 1), col);
    return true;
}

// Kiln's mark (its own art: the launcher's icon), loaded at the first use
KilnHandle g_mark = 0;
bool g_mark_tried = false;
KilnHandle mark() {
    if (!g_mark_tried) {
        g_mark_tried = true;
        g_mark = image_load(g_owner, skin::kMarkPng, sizeof skin::kMarkPng);
    }
    return g_mark;
}

void sound(uint32_t s) { theme_table()->sound(s); }

// A soft shadow under a box (box-shadow 0 dy blur): stacked rounded rectangles, each a little larger and fainter.
void shadow(ImDrawList* d, const Box& b, float dy, float blur, uint32_t rgba, float alpha) {
    constexpr int kSteps = 6;
    for (int i = 0; i < kSteps; ++i) {
        const float k = (i + 1) / static_cast<float>(kSteps), grow = blur * k * 0.6f;
        d->AddRectFilled(ImVec2(b.x0 - grow, b.y0 + dy - grow), ImVec2(b.x1 + grow, b.y1 + dy + grow), u32(rgba, alpha / kSteps), grow);
    }
}

// The close button's x and the notices' tone glyphs, drawn when the game's icons are not there.
void cross(ImDrawList* d, ImVec2 c, float arm, ImU32 col, float thick) {
    d->AddLine(ImVec2(c.x - arm, c.y - arm), ImVec2(c.x + arm, c.y + arm), col, thick);
    d->AddLine(ImVec2(c.x - arm, c.y + arm), ImVec2(c.x + arm, c.y - arm), col, thick);
}
void tone_glyph(ImDrawList* d, uint32_t tone, const Box& b, ImU32 col, float s) {
    const ImVec2 c((b.x0 + b.x1) * 0.5f, (b.y0 + b.y1) * 0.5f);
    const float r = b.w() * 0.5f, th = 2.2f * s;
    switch (tone) {
        case KILN_UI_CHROME_TONE_OK:
            d->AddPolyline(std::array<ImVec2, 3>{ImVec2(c.x - r * 0.75f, c.y), ImVec2(c.x - r * 0.2f, c.y + r * 0.55f),
                                                 ImVec2(c.x + r * 0.8f, c.y - r * 0.6f)}.data(), 3, col, 0, th);
            break;
        case KILN_UI_CHROME_TONE_WARN:
            d->AddTriangleFilled(ImVec2(c.x, b.y0 + r * 0.1f), ImVec2(b.x1, b.y1 - r * 0.1f), ImVec2(b.x0, b.y1 - r * 0.1f), col);
            d->AddRectFilled(ImVec2(c.x - th * 0.5f, c.y - r * 0.3f), ImVec2(c.x + th * 0.5f, c.y + r * 0.3f), IM_COL32(40, 45, 61, 255));
            d->AddRectFilled(ImVec2(c.x - th * 0.5f, c.y + r * 0.45f), ImVec2(c.x + th * 0.5f, c.y + r * 0.45f + th), IM_COL32(40, 45, 61, 255));
            break;
        case KILN_UI_CHROME_TONE_BAD: cross(d, c, r * 0.62f, col, th * 1.3f); break;  // the game's "missing" cross, as its art
        default:
            d->AddCircleFilled(c, r * 0.95f, col);
            d->AddRectFilled(ImVec2(c.x - th * 0.5f, c.y - r * 0.15f), ImVec2(c.x + th * 0.5f, c.y + r * 0.55f), IM_COL32(40, 45, 61, 255));
            d->AddCircleFilled(ImVec2(c.x, c.y - r * 0.45f), th * 0.7f, IM_COL32(40, 45, 61, 255));
            break;
    }
}

using skin::kToneArt;
constexpr int kToneToken[4] = {KILN_UI_TOKEN_INFO, KILN_UI_TOKEN_OK, KILN_UI_TOKEN_WARN, KILN_UI_TOKEN_BAD};

// A native plugin's call (it exports kiln_plugin_main): set_options is Kiln.Ui's (theme.cpp's rule).
bool from_plugin(void* ret) {
#ifdef _WIN32
    HMODULE m = nullptr;
    return GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                              static_cast<LPCWSTR>(ret), &m) &&
           m && GetProcAddress(m, "kiln_plugin_main") != nullptr;
#else
    (void)ret;
    return false;
#endif
}

// ---- windows ----
struct WinState {
    uint64_t appeared_ms = 0;
    int seen_frame = 0;
    bool close_hovered = false;
};
std::unordered_map<ImGuiID, WinState> g_wins;  // windows begun in the last minute or so (pruned in begin)

struct Open {
    ImGuiWindow* win = nullptr;
    float scale = 1;
    uint32_t flags = 0;
    float bottom_extra = 0;
    bool alpha_pushed = false;
};
std::vector<Open> g_open;
int g_open_frame = -1;

// The window's look scale: the look pushed around it (its style's DPI factor: every Kiln look is built at its scale).
float look_scale_here() {
    const float s = ImGui::GetStyle().FontScaleDpi;
    return std::isfinite(s) && s > 0 ? s : 1.0f;
}

uint32_t KILN_CALL c_begin(KilnStr name, const KilnUiChromeWindow* w) {
    if (!in_frame() || !ImGui::GetCurrentContext() || !name.ptr || !name.len) return 0;
    if (g_open_frame != ImGui::GetFrameCount()) {  // a frame's leftovers (a begin without end) do not reach the next
        g_open.clear();
        g_open_frame = ImGui::GetFrameCount();
    }
    KilnUiChromeWindow o{};
    o.flags = KILN_UI_CHROME_TITLE_ROW | KILN_UI_CHROME_CLOSE;
    if (w && w->size >= sizeof o) o = *w;
    // ImGui gets only the "###" id: the caption is the chrome's, and a label in the name would be drawn again by ImGui's own
    // title bar under the title row ("Ledger###x" and "###x" are one window; a name without "###" becomes "###name")
    const std::string_view given(name.ptr, name.len);
    const size_t id_at = given.find("###");
    const std::string nm = id_at == std::string_view::npos ? "###" + std::string(given) : std::string(given.substr(id_at));
    const std::string caption(o.caption.ptr && o.caption.len ? std::string(o.caption.ptr, o.caption.len) : std::string());
    const KilnUiTokens t = theme_tokens_now();
    const uint32_t* c = t.colors;
    const float s = look_scale_here();
    const bool row = (o.flags & KILN_UI_CHROME_TITLE_ROW) != 0, has_close = row && (o.flags & KILN_UI_CHROME_CLOSE);
    const float panel_alpha = std::isfinite(o.panel_alpha) && o.panel_alpha > 0 ? std::min(o.panel_alpha, 1.0f) : 1.0f;

    // appearing: opened, or shown again after a frame without it
    ImGuiWindow* before = ImGui::FindWindowByName(nm.c_str());
    const bool appearing = !before || !before->WasActive;
    const ImGuiID wid = ImHashStr(nm.c_str());
    const int frame = ImGui::GetFrameCount();
    if (frame % 3600 == 0)  // windows not begun for a while (a screen whose title changes is a new window each time)
        std::erase_if(g_wins, [&](const auto& kv) { return frame - kv.second.seen_frame > 3600; });
    WinState& st = g_wins[wid];
    st.seen_frame = frame;
    const uint64_t now = now_ms();
    if (appearing) st.appeared_ms = now;
    const float fade = (o.flags & KILN_UI_CHROME_NO_MOTION) ? 1.0f : skin::appear_alpha(t, static_cast<float>(now - st.appeared_ms));

    // the muted note after the caption (KilnUiChromeWindow.note, 0.2.0-dev.33.2): only in a title row
    const std::string note(row && o.note.ptr && o.note.len ? std::string(o.note.ptr, o.note.len) : std::string());
    const float cap_w = row && !caption.empty() ? text_w(KILN_TEXT_STYLE_UI_MARK, caption, units::kCaption, s) / s : 0.0f;
    const float note_w = !note.empty() ? text_w(KILN_TEXT_STYLE_UI_MARK, note, units::kCaption, s) / s : 0.0f;
    const skin::Chrome ch = skin::chrome(before ? before->Size.x / s : 0.0f, skin::caption_span(cap_w, note_w), row, has_close);

    ImGuiStyle& gs = ImGui::GetStyle();
    ImGui::PushStyleVar(ImGuiStyleVar_Alpha, gs.Alpha * fade);  // kept until end: the contents fade in with the frame
    ImGui::PushStyleVar(ImGuiStyleVar_WindowPadding, ImVec2(ch.pad_x * s, ch.pad_y * s));
    ImGui::PushStyleVar(ImGuiStyleVar_WindowBorderSize, 0.0f);
    ImGui::PushStyleVar(ImGuiStyleVar_WindowRounding, 0.0f);
    ImGui::PushStyleVar(ImGuiStyleVar_WindowMinSize, ImVec2(std::max(gs.WindowMinSize.x, ch.min_width * s), gs.WindowMinSize.y));
    int vars = 4;
    if (row) {  // ImGui's title bar carries the title row: its height is the font's plus the frame padding twice
        ImGui::PushStyleVar(ImGuiStyleVar_FramePadding, ImVec2(gs.FramePadding.x, std::max(0.0f, (ch.title_bar * s - ImGui::GetFontSize()) * 0.5f)));
        ++vars;
    }
    // the surface is the chrome's own (below): ImGui's background and title bar stay clear
    for (ImGuiCol col : {ImGuiCol_WindowBg, ImGuiCol_TitleBg, ImGuiCol_TitleBgActive, ImGuiCol_TitleBgCollapsed})
        ImGui::PushStyleColor(col, ImVec4(0, 0, 0, 0));
    // no collapse (the title row has no arrow); no "unsaved" bullet of ImGui's own title bar in the title row (a caller
    // still on ImGui 1.89's numbers passes bit 18 for NoNavInputs, which is UnsavedDocument in 1.93)
    ImGuiWindowFlags flags = (static_cast<ImGuiWindowFlags>(o.window_flags) | ImGuiWindowFlags_NoCollapse) & ~ImGuiWindowFlags_UnsavedDocument;
    if (row) flags &= ~ImGuiWindowFlags_NoTitleBar;
    else flags |= ImGuiWindowFlags_NoTitleBar;
    const bool visible = ImGui::Begin(nm.c_str(), nullptr, flags);
    ImGui::PopStyleColor(4);
    ImGui::PopStyleVar(vars);
    widgets_window_begun();  // kiln.ui.widgets' mark, as kiln.ui's own window begin (ui.cpp t_window_begin)
    ImGuiWindow* win = ImGui::GetCurrentWindow();
    g_open.push_back({win, s, o.flags, ch.bottom_extra, true});

    uint32_t result = (visible ? uint32_t{KILN_UI_CHROME_VISIBLE} : 0u) | (appearing ? uint32_t{KILN_UI_CHROME_APPEARING} : 0u);
    if (appearing && has_close && !(o.flags & KILN_UI_CHROME_SILENT)) sound(KILN_UI_SOUND_OPEN);
    if (!win || win->Hidden) return result;

    // the surface, the shadow under it and the title row: drawn before the contents, over the whole window
    const ImVec2 p = win->Pos, sz = win->Size;
    const Box all{p.x, p.y, p.x + sz.x, p.y + sz.y};
    shadow(ImGui::GetBackgroundDrawList(), all, units::kShadowY * s, units::kShadowBlur * s, 0x090d174fu, fade * panel_alpha);
    ImDrawList* d = win->DrawList;
    d->PushClipRect(ImVec2(all.x0 - units::kFrameOut * s, all.y0 - units::kFrameOut * s),
                    ImVec2(all.x1 + units::kFrameOut * s, all.y1 + units::kFrameOut * s), false);
    const uint32_t panel = c[KILN_UI_TOKEN_PANEL];
    const uint32_t top = look::mix(panel, c[KILN_UI_TOKEN_INK], 0.01f), bottom = look::mix(panel, c[KILN_UI_TOKEN_LIST_BOTTOM], 0.35f);
    const float pa = panel_alpha * fade;
    d->AddRectFilledMultiColor(ImVec2(all.x0, all.y0), ImVec2(all.x1, all.y1), u32(top, pa), u32(look::mix(top, bottom, 0.5f), pa),
                               u32(bottom, pa), u32(look::mix(top, bottom, 0.5f), pa));
    if (row) {
        const Box mk{p.x + ch.mark.x0 * s, p.y + ch.mark.y0 * s, p.x + ch.mark.x1 * s, p.y + ch.mark.y1 * s};
        image(d, o.mark ? o.mark : mark(), mk, IM_COL32(255, 255, 255, static_cast<int>(255 * fade)));
        if (!caption.empty() || !note.empty()) {
            // the caption between the mark and the close button: cut to fit
            float room = (has_close ? sz.x - (units::kWinPadX + units::kHead + units::kRowGap) * s : sz.x - units::kWinPadX * s) - (p.x + ch.caption_x * s - p.x);
            d->PushClipRect(ImVec2(p.x + ch.caption_x * s, p.y), ImVec2(p.x + ch.caption_x * s + std::max(0.0f, room), p.y + ch.title_bar * s + ch.pad_y * s), true);
            if (!caption.empty())
                text(d, KILN_TEXT_STYLE_UI_MARK, p.x + ch.caption_x * s, p.y + ch.row_y * s, caption, units::kCaption, s,
                     with_alpha(c[KILN_UI_TOKEN_CAPTION_GOLD], fade), KILN_RENDER_TEXT_CENTER_Y);
            if (!note.empty())
                text(d, KILN_TEXT_STYLE_UI_MARK, p.x + (ch.caption_x + cap_w + (cap_w > 0 ? units::kMarkGap : 0.0f)) * s,
                     p.y + ch.row_y * s, note, units::kCaption, s, with_alpha(c[KILN_UI_TOKEN_MUTED], fade), KILN_RENDER_TEXT_CENTER_Y);
            d->PopClipRect();
        }
        if (has_close) {
            const Box cb{p.x + sz.x - (units::kWinPadX + units::kHead) * s, p.y + units::kWinPadTop * s, p.x + sz.x - units::kWinPadX * s,
                         p.y + (units::kWinPadTop + units::kHead) * s};
            const ImRect bb(ImVec2(cb.x0, cb.y0), ImVec2(cb.x1, cb.y1));
            const ImGuiID id = win->GetID("#kiln.chrome.close");
            ImGuiContext& g = *GImGui;
            // a title bar item, as ImGui's own close button: the menu layer, not a default focus
            const ImGuiItemFlags backup = g.CurrentItemFlags;
            g.CurrentItemFlags |= ImGuiItemFlags_NoNavDefaultFocus;
            win->DC.NavLayerCurrent = ImGuiNavLayer_Menu;
            ImGui::PushClipRect(ImVec2(all.x0, all.y0), ImVec2(all.x1, all.y1), false);
            bool hovered = false, held = false, pressed = false;
            if (ImGui::ItemAdd(bb, id)) pressed = ImGui::ButtonBehavior(bb, id, &hovered, &held);
            ImGui::PopClipRect();
            win->DC.NavLayerCurrent = ImGuiNavLayer_Main;
            g.CurrentItemFlags = backup;
            if (hovered && !st.close_hovered) sound(KILN_UI_SOUND_HOVER);
            st.close_hovered = hovered;
            if (hovered || held) d->AddRectFilled(bb.Min, bb.Max, u32(c[held ? KILN_UI_TOKEN_SELECTED : KILN_UI_TOKEN_HOVER_CONTROL], fade));
            d->AddRect(bb.Min, bb.Max, u32(c[KILN_UI_TOKEN_FIELD_EDGE], fade), 0, 0, std::max(1.0f, t.metrics[KILN_UI_METRIC_HAIRLINE] * s));
            const float travel = held ? t.motion[KILN_UI_MOTION_PRESS_TRAVEL] * s : 0.0f;  // a press sinks the x one unit
            cross(d, ImVec2((cb.x0 + cb.x1) * 0.5f, (cb.y0 + cb.y1) * 0.5f + travel), units::kCloseArm * s,
                  u32(look::mix(c[KILN_UI_TOKEN_INK], c[KILN_UI_TOKEN_SUB], 0.35f), fade), std::max(1.0f, 1.6f * s));
            if (g.NavId == id && g.NavCursorVisible) {  // the focus outline: FOCUS_WIDTH in gold, FOCUS_OFFSET out
                const float fw = t.metrics[KILN_UI_METRIC_FOCUS_WIDTH] * s, off = t.metrics[KILN_UI_METRIC_FOCUS_OFFSET] * s + fw * 0.5f;
                d->AddRect(ImVec2(cb.x0 - off, cb.y0 - off), ImVec2(cb.x1 + off, cb.y1 + off), u32(c[KILN_UI_TOKEN_GOLD], fade), 0, 0, fw);
            }
            if (pressed) {
                result |= KILN_UI_CHROME_CLOSED;
                if (!(o.flags & KILN_UI_CHROME_SILENT)) sound(KILN_UI_SOUND_CLOSE);
            }
        }
    }
    d->PopClipRect();
    return result;
}

void KILN_CALL c_end() {
    if (!in_frame() || !ImGui::GetCurrentContext()) return;
    if (g_open_frame != ImGui::GetFrameCount() || g_open.empty()) return;  // no begin of this frame to end
    const Open o = g_open.back();
    g_open.pop_back();
    // what the window's callback left open (a panel, a list, a child window: it threw) ends first, so this End() ends the
    // window and the next one does not draw inside a child (kiln.ui.widgets, as ui.cpp's t_window_end)
    widgets_window_ending();
    ImGuiWindow* win = ImGui::GetCurrentWindow();
    if (win == o.win && !win->SkipItems && o.bottom_extra > 0) {
        // the design's bottom padding: WindowPadding holds the smaller top one (window_skin.h chrome)
        const float extra = o.bottom_extra * o.scale - ImGui::GetStyle().ItemSpacing.y;
        if (extra > 0) ImGui::Dummy(ImVec2(0, extra));
    }
    if (win == o.win && !win->Hidden) {
        const KilnUiTokens t = theme_tokens_now();
        const float s = o.scale, out = units::kFrameOut * s;
        const Box all{win->Pos.x, win->Pos.y, win->Pos.x + win->Size.x, win->Pos.y + win->Size.y};
        ImGui::PushClipRect(ImVec2(all.x0 - out, all.y0 - out), ImVec2(all.x1 + out, all.y1 + out), false);
        KilnUiArt frame{};
        const bool framed = !(o.flags & KILN_UI_CHROME_NO_FRAME) && art(art::kArtPaths[KILN_UI_ART_FRAME_FULL], &frame) &&
                            nine(frame, KILN_UI_LAYER_WINDOW, Box{all.x0 - out, all.y0 - out, all.x1 + out, all.y1 + out},
                                 t.metrics[KILN_UI_METRIC_FRAME_EDGE] * s, KILN_UI_NINE_NO_CENTER);
        if (!framed)  // no frame art (or none asked for): the surface's hairline edge
            win->DrawList->AddRect(ImVec2(all.x0, all.y0), ImVec2(all.x1, all.y1), u32(t.colors[KILN_UI_TOKEN_EDGE], ImGui::GetStyle().Alpha), 0, 0,
                                   std::max(1.0f, t.metrics[KILN_UI_METRIC_HAIRLINE] * s));
        ImGui::PopClipRect();
    }
    ImGui::End();
    if (o.alpha_pushed) ImGui::PopStyleVar(1);
}

// A mod's text as drawn: at most `cap` bytes of it, cut at a character's start (never more is measured or drawn)
std::string_view view(const KilnStr& k, size_t cap) {
    if (!k.ptr || !k.len) return {};
    size_t n = std::min<size_t>(k.len, cap);
    while (n > 0 && n < k.len && skin::utf8_cont(static_cast<unsigned char>(k.ptr[n]))) --n;
    return {k.ptr, n};
}

// ---- HUD boxes of this frame (hud writes, toasts reads), canvas units ----
int g_hud_frame = -1;
Box g_hud[KILN_UI_ANCHOR_COUNT];
Box g_placed[KILN_UI_ANCHOR_COUNT];  // an arranged group in screen pixels, no longer tied to its original column

// The canvas of Kiln's game look now: its origin in pixels and pixels per unit.
struct Canvas {
    float x = 0, y = 0, w = 1920, h = 1080, s = 1;  // w, h: units
};
Canvas canvas() {
    const ImVec2 ds = ImGui::GetIO().DisplaySize;
    const KilnUiTokens t = theme_tokens_now();
    const KilnUiScale sc = scale_now(ds.x, ds.y, t.text_scale);
    Canvas c;
    c.s = sc.scale > 0 ? sc.scale : 1;
    c.x = sc.viewport_x, c.y = sc.viewport_y;
    c.w = (sc.viewport_width > 0 ? sc.viewport_width : ds.x) / c.s;
    c.h = (sc.viewport_height > 0 ? sc.viewport_height : ds.y) / c.s;
    return c;
}

void hud_frame() {
    if (g_hud_frame == ImGui::GetFrameCount()) return;
    g_hud_frame = ImGui::GetFrameCount();
    for (Box& b : g_hud) b = Box{};
    for (Box& b : g_placed) b = Box{};
}

void KILN_CALL c_hud_layout(uint32_t anchor, const KilnUiChromeLine* lines, uint32_t n, KilnUiChromeHudLayout* layout) {
    if (layout && layout->size < sizeof(*layout)) return;
    if (!in_frame() || !ImGui::GetCurrentContext() || !lines || !n) return;
    hud_frame();
    if (anchor >= KILN_UI_ANCHOR_COUNT) anchor = KILN_UI_ANCHOR_TOP_LEFT;
    n = std::min<uint32_t>(n, 32);
    const KilnUiTokens t = theme_tokens_now();
    Canvas cv = canvas();
    float s = cv.s;
    constexpr size_t kLineBytes = 512;  // a line is one row: no more of a mod's text is measured than a screen shows
    constexpr const char* kDot = "\xC2\xB7";
    const float dot_w = text_w(KILN_TEXT_STYLE_UI_CONTROL, kDot, units::kHudText, s) / s;
    float wmax = 0;
    std::vector<skin::HudParts> parts(n);
    std::vector<char> icons(n, 0);  // the line's icon draws (a live kiln.ui image)
    for (uint32_t i = 0; i < n; ++i) {
        const KilnUiChromeLine& l = lines[i];
        const float tw = text_w(KILN_TEXT_STYLE_UI_CONTROL, view(l.text, kLineBytes), units::kHudText, s) / s;
        const float vw = text_w(KILN_TEXT_STYLE_UI_LIST_NAME, view(l.value, kLineBytes), units::kHudText, s) / s;
        ImTextureRef tex;
        icons[i] = l.icon && image_texture(l.icon, &tex);
        parts[i] = skin::hud_parts(icons[i], tw, dot_w, vw);
        wmax = std::max(wmax, parts[i].width);
    }
    const float bw = 2 + 2 * units::kHudPadX + wmax, bh = skin::hud_height(n, t.text_scale);
    skin::Anchor a = skin::anchor(anchor, cv.w, cv.h, t.metrics[KILN_UI_METRIC_OUTER_INSET]);
    Box u{a.x - a.ax * bw, a.y - a.ay * bh, a.x - a.ax * bw + bw, a.y - a.ay * bh + bh};
    Box b{cv.x + u.x0 * s, cv.y + u.y0 * s, cv.x + u.x1 * s, cv.y + u.y1 * s};
    g_hud[anchor] = g_placed[anchor] = {};
    const ImVec2 display = ImGui::GetIO().DisplaySize;
    const bool placed = layout && skin::arrange(*layout, b, s, display.x, display.y);
    if (layout && (layout->flags & KILN_UI_HUD_HIDDEN)) return;
    if (placed) {
        // Draw the same line parts relative to the placed top left. Only the group's unit scale changes.
        const auto& r = layout->rect;
        g_placed[anchor] = b = {r.x, r.y, r.x + r.width, r.y + r.height};
        cv.x = r.x, cv.y = r.y;
        s = layout->applied_scale;
        u = {0, 0, bw, bh};
        a.ax = (layout->anchor % 3) * 0.5f;
    } else g_hud[anchor] = u;
    ImDrawList* d = ImGui::GetBackgroundDrawList();  // the play view's: under Kiln's windows and menu
    d->AddRectFilled(ImVec2(b.x0, b.y0), ImVec2(b.x1, b.y1), u32(t.colors[KILN_UI_TOKEN_TOAST]));
    d->AddRect(ImVec2(b.x0, b.y0), ImVec2(b.x1, b.y1), u32(t.colors[KILN_UI_TOKEN_DIVIDER]), 0, 0, std::max(1.0f, s));
    const float line = units::kHudText * units::kLine * t.text_scale;
    const uint32_t dot_rgba = 0xa5977dffu;  // .hudline i { color: #a5977d }
    float y = u.y0 + 1 + units::kHudPadY;
    for (uint32_t i = 0; i < n; ++i) {
        const KilnUiChromeLine& l = lines[i];
        const skin::HudParts& p = parts[i];
        const float x = a.ax < 0.25f ? u.x0 + 1 + units::kHudPadX : a.ax > 0.75f ? u.x1 - 1 - units::kHudPadX - p.width : (u.x0 + u.x1 - p.width) * 0.5f;
        const float cy = cv.y + (y + line * 0.5f) * s;
        const uint32_t ink = l.color ? l.color : t.colors[KILN_UI_TOKEN_INK];
        if (p.width > 0) {
            const float ih = units::kHudIcon * s;
            if (icons[i])
                image(d, l.icon, Box{cv.x + (x + p.icon_x) * s, cy - ih * 0.5f, cv.x + (x + p.icon_x) * s + ih, cy + ih * 0.5f}, IM_COL32_WHITE);
            if (const std::string_view tx = view(l.text, kLineBytes); !tx.empty())
                text(d, KILN_TEXT_STYLE_UI_CONTROL, cv.x + (x + p.text_x) * s, cy, tx, units::kHudText, s, ink, KILN_RENDER_TEXT_CENTER_Y);
            if (p.dot) text(d, KILN_TEXT_STYLE_UI_CONTROL, cv.x + (x + p.dot_x) * s, cy, kDot, units::kHudText, s, dot_rgba, KILN_RENDER_TEXT_CENTER_Y);
            if (const std::string_view v = view(l.value, kLineBytes); !v.empty())
                text(d, KILN_TEXT_STYLE_UI_LIST_NAME, cv.x + (x + p.value_x) * s, cy, v, units::kHudText, s, ink, KILN_RENDER_TEXT_CENTER_Y);
        }
        y += line + units::kHudLineGap;
    }
}

void KILN_CALL c_hud(uint32_t anchor, const KilnUiChromeLine* lines, uint32_t n) {
    c_hud_layout(anchor, lines, n, nullptr);
}

// ---- notices ----
std::vector<uint64_t> g_sounded;  // ids whose entrance sound played (pruned to the ids still listed)

struct Laid {
    float w = 0, h = 0;                    // units
    std::vector<skin::Span> title, body;   // wrapped lines
    bool body_in_title = false;            // the body's lines are the rest of a long title (skin::toast_lines)
};

// A notice's text as drawn: a mod's text beyond what four lines can show is never measured (view, above)
constexpr size_t kTitleBytes = 512, kBodyBytes = 2048, kCaptionBytes = 128;

Laid lay_out(const KilnUiChromeToast& e, float s, float ts) {
    Laid l;
    const std::string_view title = view(e.title, kTitleBytes);
    const std::string_view body = view(e.body, kBodyBytes);
    if (e.place == KILN_UI_PLACE_TOP_CENTER) {
        // one message (Kiln.Ui hands a server notice's lines joined as its title)
        const std::string_view cap = view(e.caption, kCaptionBytes);
        const float room = units::kNoticeMaxWidth - skin::notice_text_x() - units::kNoticePadX - 1;
        auto width = [&](std::string_view v) { return text_w(KILN_TEXT_STYLE_UI_LIST_NAME, v, units::kNoticeTitle, s) / s; };
        l.title = skin::wrap(title, room, width, 3, width("\xE2\x80\xA6"));
        float tw = 0;
        for (const auto& sp : l.title) tw = std::max(tw, width(title.substr(sp.at, sp.len)) + (sp.ellipsis ? width("\xE2\x80\xA6") : 0));
        const float cw = text_w(KILN_TEXT_STYLE_UI_MARK, cap, units::kNoticeCaption, s) / s;
        l.w = skin::notice_text_x() + std::max(tw, cw) + units::kNoticePadX + 1;
        l.h = skin::notice_height(l.title.size(), ts);
        return l;
    }
    const float room = skin::toast_text_w();
    auto tw = [&](std::string_view v) { return text_w(KILN_TEXT_STYLE_UI_LIST_NAME, v, units::kToastTitle, s) / s; };
    auto bw = [&](std::string_view v) { return text_w(KILN_TEXT_STYLE_UI_SECONDARY, v, units::kToastBody, s) / s; };
    skin::ToastLines tl = skin::toast_lines(title, body, room, tw, bw, 2, static_cast<size_t>(units::kToastBodyLines), tw("\xE2\x80\xA6"),
                                            bw("\xE2\x80\xA6"));
    l.title = std::move(tl.title);
    l.body = std::move(tl.body);
    l.body_in_title = tl.body_in_title;
    l.w = units::kToastWidth;
    l.h = skin::toast_height(l.title.size(), l.body.size(), ts);
    return l;
}

void draw_lines(ImDrawList* d, uint32_t style, std::string_view src, const std::vector<skin::Span>& lines, float x, float y, float size,
                float line_h, float s, uint32_t rgba) {
    for (const auto& sp : lines) {
        std::string ln(src.substr(sp.at, sp.len));
        if (sp.ellipsis) ln += "\xE2\x80\xA6";
        text(d, style, x, y + line_h * s * 0.5f, ln, size, s, rgba, KILN_RENDER_TEXT_CENTER_Y);
        y += line_h * s;
    }
}

void draw_toast(ImDrawList* d, const KilnUiChromeToast& e, const Laid& l, const Box& b, float alpha, const KilnUiTokens& t, float s) {
    const uint32_t* c = t.colors;
    const uint32_t tone = c[kToneToken[std::min<uint32_t>(e.tone, 3)]];
    const float ts = t.text_scale;
    shadow(d, b, units::kToastShadowY * s, units::kToastShadowBlur * s, 0x10141d66u, alpha);
    d->AddRectFilled(ImVec2(b.x0, b.y0), ImVec2(b.x1, b.y1), u32(c[KILN_UI_TOKEN_TOAST], alpha));
    d->AddRect(ImVec2(b.x0, b.y0), ImVec2(b.x1, b.y1), u32(c[KILN_UI_TOKEN_TOAST_EDGE], alpha), 0, 0, std::max(1.0f, s));
    d->AddRectFilled(ImVec2(b.x0, b.y0), ImVec2(b.x0 + units::kToastEdge * s, b.y1), u32(tone, alpha));
    // the tone's icon: the game's, tinted; else Kiln's own glyph
    const Box ib{b.x0 + (units::kToastEdge + units::kToastPadL) * s, b.y0 + (1 + units::kToastPadT + units::kToastIconTop) * s,
                 b.x0 + (units::kToastEdge + units::kToastPadL + units::kToastIcon) * s,
                 b.y0 + (1 + units::kToastPadT + units::kToastIconTop + units::kToastIcon) * s};
    KilnUiArt icon{};
    if (!(art(kToneArt[std::min<uint32_t>(e.tone, 3)], &icon) && image(d, icon.image, ib, u32(tone, alpha))))
        tone_glyph(d, e.tone, ib, u32(tone, alpha), s);
    const float x = b.x0 + skin::toast_text_x() * s;
    float y = b.y0 + (1 + units::kToastPadT) * s;
    const float cap_line = units::kToastCaption * units::kLine * ts;
    if (const std::string_view cap = view(e.caption, kCaptionBytes); !cap.empty())
        text(d, KILN_TEXT_STYLE_UI_CAPTION, x, y + cap_line * s * 0.5f, cap, units::kToastCaption, s,
             with_alpha(tone, alpha), KILN_RENDER_TEXT_CENTER_Y);
    y += (cap_line + units::kToastTitleGap) * s;
    const std::string_view title = view(e.title, kTitleBytes);
    draw_lines(d, KILN_TEXT_STYLE_UI_LIST_NAME, title, l.title, x, y, units::kToastTitle, units::kToastTitle * units::kLine * ts, s,
               with_alpha(c[KILN_UI_TOKEN_INK], alpha));
    y += (std::max<size_t>(1, l.title.size()) * units::kToastTitle * units::kLine * ts + units::kToastTitleGap) * s;
    const std::string_view body = l.body_in_title ? title : view(e.body, kBodyBytes);
    draw_lines(d, KILN_TEXT_STYLE_UI_SECONDARY, body, l.body, x, y, units::kToastBody, units::kToastBody * units::kLine * ts, s,
               with_alpha(c[KILN_UI_TOKEN_SUB], alpha));
    // one the player clicks away: a small cross in the corner (0.2.0-dev.32.11)
    if (e.flags & KILN_UI_TOAST_DISMISS) {
        const Box m = skin::close_mark(b, s);
        const uint32_t col = u32(c[KILN_UI_TOKEN_SUB], alpha);
        const float w = std::max(1.0f, 1.5f * s);
        d->AddLine(ImVec2(m.x0, m.y0), ImVec2(m.x1, m.y1), col, w);
        d->AddLine(ImVec2(m.x0, m.y1), ImVec2(m.x1, m.y0), col, w);
        return;
    }
    // Kiln's ember diamond in the corner: the notice is Kiln's
    const ImVec2 sp(b.x1 - (units::kSparkRight + units::kSpark * 0.5f) * s, b.y0 + (units::kSparkTop + units::kSpark * 0.5f) * s);
    const float r = units::kSpark * 0.7071f * s;
    d->AddQuadFilled(ImVec2(sp.x, sp.y - r), ImVec2(sp.x + r, sp.y), ImVec2(sp.x, sp.y + r), ImVec2(sp.x - r, sp.y), u32(c[KILN_UI_TOKEN_EMBER], alpha));
}

void draw_notice(ImDrawList* d, const KilnUiChromeToast& e, const Laid& l, const Box& b, float alpha, const KilnUiTokens& t, float s) {
    const uint32_t* c = t.colors;
    const float ts = t.text_scale;
    shadow(d, b, units::kToastShadowY * s, units::kToastShadowBlur * s, 0x10141d66u, alpha);
    d->AddRectFilled(ImVec2(b.x0, b.y0), ImVec2(b.x1, b.y1), u32(c[KILN_UI_TOKEN_TOAST], alpha));
    d->AddRect(ImVec2(b.x0, b.y0), ImVec2(b.x1, b.y1), u32(c[KILN_UI_TOKEN_DIVIDER], alpha), 0, 0, std::max(1.0f, s));
    const float cap_line = std::max(units::kNoticeCaption, units::kStrut) * units::kLine * ts;
    const float text_h = cap_line + std::max<size_t>(1, l.title.size()) * units::kNoticeTitle * units::kLine * ts;
    const float inner = b.h() / s - 2 - 2 * units::kNoticePadY;
    const float ty = b.y0 + (1 + units::kNoticePadY + std::max(0.0f, (inner - text_h) * 0.5f)) * s;
    const float my = b.y0 + (1 + units::kNoticePadY + (inner - units::kNoticeMark) * 0.5f) * s;
    const Box mk{b.x0 + (1 + units::kNoticePadX) * s, my, b.x0 + (1 + units::kNoticePadX + units::kNoticeMark) * s, my + units::kNoticeMark * s};
    image(d, mark(), mk, IM_COL32(255, 255, 255, static_cast<int>(255 * alpha)));
    const float x = b.x0 + skin::notice_text_x() * s;
    // the caption sits on the body's baseline in its line (an inline caption in the design's block)
    if (const std::string_view cap = view(e.caption, kCaptionBytes); !cap.empty())
        text(d, KILN_TEXT_STYLE_UI_MARK, x, ty + cap_line * 0.6f * s, cap, units::kNoticeCaption, s,
             with_alpha(c[KILN_UI_TOKEN_CAPTION_GOLD], alpha), KILN_RENDER_TEXT_CENTER_Y);
    const std::string_view title = view(e.title, kTitleBytes);
    draw_lines(d, KILN_TEXT_STYLE_UI_LIST_NAME, title, l.title, x, ty + cap_line * s, units::kNoticeTitle, units::kNoticeTitle * units::kLine * ts, s,
               with_alpha(c[KILN_UI_TOKEN_INK], alpha));
}

// Each notice's lines, measured once (a toast is drawn every frame for seconds; measuring is a styled text pass per word):
// by id, kept while its text, place, the scale, the player's text scale, the tokens and the fonts stay the same, dropped
// when the notice is no longer listed.
struct LaidKey {
    uint64_t text = 0;
    float s = 0, ts = 0;
    uint32_t place = 0, revision = 0, faces = 0;
    int sources = 0;
    bool operator==(const LaidKey&) const = default;
};
struct LaidEntry {
    LaidKey key;
    Laid laid;
    bool filled = false;
};
std::unordered_map<uint64_t, LaidEntry> g_laid;

uint64_t fnv(uint64_t h, std::string_view v) {
    for (const unsigned char ch : v) h = (h ^ ch) * 1099511628211ull;
    return (h ^ 0x1ffu) * 1099511628211ull;  // a separator: ("ab", "c") is not ("a", "bc")
}

const Laid& laid_for(const KilnUiChromeToast& e, float s, const KilnUiTokens& t) {
    LaidKey k;
    k.text = fnv(fnv(fnv(1469598103934665603ull, view(e.caption, kCaptionBytes)), view(e.title, kTitleBytes)), view(e.body, kBodyBytes));
    k.s = s, k.ts = t.text_scale, k.place = e.place, k.revision = t.revision, k.faces = style_game_faces();
    k.sources = ImGui::GetIO().Fonts->Sources.Size;  // a language's font merged into the faces measures differently
    LaidEntry& c = g_laid[e.id];
    if (!c.filled || !(c.key == k)) {
        c.key = k;
        c.laid = lay_out(e, s, t.text_scale);
        c.filled = true;
    }
    return c.laid;
}

uint32_t KILN_CALL c_toasts_avoiding(KilnUiChromeToast* list, uint32_t n, const KilnUiRect* panels, uint32_t count) {
    if (!list || !n) return 0;
    for (uint32_t i = 0; i < n; ++i)
        if (list[i].size < sizeof(KilnUiChromeToast)) return 0;
    if (!in_frame() || !ImGui::GetCurrentContext()) return n;
    hud_frame();
    const KilnUiTokens t = theme_tokens_now();
    const Canvas cv = canvas();
    const float s = cv.s;
    // Only these notices borrow the panels. Resolve the actual animated rectangle, including for hit testing.
    std::vector<Box> obstacles;
    for (uint32_t i = 0; panels && i < count; ++i) {
        const auto& p = panels[i];
        if (p.width > 0 && p.height > 0 && std::isfinite(p.x + p.width) && std::isfinite(p.y + p.height))
            obstacles.push_back({p.x, p.y, p.x + p.width, p.y + p.height});
    }
    for (const auto& b : g_placed)
        if (b.h() > 0) obstacles.push_back(b);
    const bool arranged = !obstacles.empty();
    // A sideways move may encounter an unmoved HUD box in the next column.
    for (const auto& b : g_hud)
        if (b.h() > 0) obstacles.push_back({cv.x + b.x0 * s, cv.y + b.y0 * s, cv.x + b.x1 * s, cv.y + b.y1 * s});
    const Box view{cv.x, cv.y, cv.x + cv.w * s, cv.y + cv.h * s};
    skin::stagger(list, n, t.motion[KILN_UI_MOTION_NOTICE_IN_MS]);
    std::vector<skin::Phase> ph(n);
    uint32_t left = 0;
    bool sounded = false;
    for (uint32_t i = 0; i < n; ++i) {
        KilnUiChromeToast& e = list[i];
        if (e.place >= KILN_UI_PLACE_COUNT) e.place = KILN_UI_PLACE_STACK;
        ph[i] = skin::phase(t, e.age_ms - e.delay_ms, e.hold_ms);
        e.state = ph[i].state;
        if (e.state != KILN_UI_TOAST_DONE) ++left;
        if ((e.state == KILN_UI_TOAST_ENTERING || e.state == KILN_UI_TOAST_SHOWN) &&
            std::find(g_sounded.begin(), g_sounded.end(), e.id) == g_sounded.end()) {
            g_sounded.push_back(e.id);
            if (!sounded) sound(KILN_UI_SOUND_NOTICE);  // one a frame, however many start together
            sounded = true;
        }
    }
    auto listed = [&](uint64_t id) {
        for (uint32_t i = 0; i < n; ++i)
            if (list[i].id == id && list[i].state != KILN_UI_TOAST_DONE) return true;
        return false;
    };
    std::erase_if(g_sounded, [&](uint64_t id) { return !listed(id); });
    std::erase_if(g_laid, [&](const auto& kv) { return !listed(kv.first); });
    ImDrawList* d = ImGui::GetForegroundDrawList();
    // a left click this frame, only seen (it reaches the game: no capture, no hover claim): a dismissible toast under it is
    // told KILN_UI_TOAST_CLICKED
    const ImGuiIO& io = ImGui::GetIO();
    const bool pressed = ImGui::IsMouseClicked(ImGuiMouseButton_Left);
    for (uint32_t i = 0; i < n; ++i) list[i].flags &= ~KILN_UI_TOAST_CLICKED;
    for (uint32_t pl = 0; pl < KILN_UI_PLACE_COUNT; ++pl) {
        std::vector<uint32_t> idx;
        for (uint32_t i = 0; i < n; ++i)
            if (list[i].place == pl && ph[i].state != KILN_UI_TOAST_WAITING && ph[i].state != KILN_UI_TOAST_DONE) idx.push_back(i);
        if (idx.empty()) continue;
        skin::Place place = skin::place(pl, cv.w, cv.h, t.metrics[KILN_UI_METRIC_OUTER_INSET]);
        const uint32_t ha = skin::anchor_of_place(pl);
        if (ha < KILN_UI_ANCHOR_COUNT) skin::clear_of(place, g_hud[ha], units::kToastGap);
        // and the place's column ends before any other HUD box it would grow into
        const float col_w = pl == KILN_UI_PLACE_TOP_CENTER ? units::kNoticeMaxWidth : units::kToastWidth, col_x = place.x - place.ax * col_w;
        for (const Box& hb : g_hud) skin::stop_at(place, col_x, col_x + col_w, hb, units::kToastGap);
        std::vector<const Laid*> laid;
        std::vector<float> h, top(idx.size());
        std::unique_ptr<bool[]> shown(new bool[idx.size()]);
        for (uint32_t i : idx) {
            laid.push_back(&laid_for(list[i], s, t));
            h.push_back(laid.back()->h);
        }
        skin::stack(h.data(), idx.size(), place, units::kToastGap, top.data(), shown.get());
        // Give newer notices first choice of the available space. Keep the legacy draw order when no panel moved.
        for (size_t j = 0; j < idx.size(); ++j) {
            const size_t k = arranged ? idx.size() - 1 - j : j;
            if (!shown[k]) continue;
            const KilnUiChromeToast& e = list[idx[k]];
            const skin::Phase& p = ph[idx[k]];
            const float x0 = place.x - place.ax * laid[k]->w, y0 = top[k] + p.shift;
            Box b{cv.x + x0 * s, cv.y + y0 * s, cv.x + (x0 + laid[k]->w) * s, cv.y + (y0 + laid[k]->h) * s};
            // A tall default group can force even the newest notice off screen in clear_of.
            // Keep ordinary legacy placements intact whenever they fit.
            if (arranged || (!obstacles.empty() && (b.y0 < view.y0 || b.y1 > view.y1))) {
                b = skin::avoid_panels(b, obstacles, view, units::kToastGap * s, place.up);
                obstacles.push_back(b);
            }
            if (pl == KILN_UI_PLACE_TOP_CENTER) draw_notice(d, e, *laid[k], b, p.alpha, t, s);
            else draw_toast(d, e, *laid[k], b, p.alpha, t, s);
            if (skin::toast_clicked(e.flags, p.state, b, pressed, io.MousePos.x, io.MousePos.y)) list[idx[k]].flags |= KILN_UI_TOAST_CLICKED;
        }
    }
    return left;
}

uint32_t KILN_CALL c_toasts(KilnUiChromeToast* list, uint32_t n) {
    return c_toasts_avoiding(list, n, nullptr, 0);
}

KilnResult KILN_CALL c_set_options(const KilnUiChromeOptions* o) {
    if (from_plugin(KILN_SKIN_RETURN_ADDRESS())) {
        static std::atomic<bool> said{false};
        if (!said.exchange(true)) logf(KILN_LOG_WARN, "ui: a native plugin called kiln.ui.chrome set_options: refused (the player chooses)");
        return KILN_ERR_UNAVAILABLE;
    }
    if (!o || o->size < sizeof(KilnUiChromeOptions)) return KILN_ERR_INVALID_ARGUMENT;
    g_match.store(o->match_game_scale != 0, std::memory_order_relaxed);
    return KILN_OK;
}

float KILN_CALL c_scale_here() {
    if (!in_frame() || !ImGui::GetCurrentContext()) return 0;
    return look_scale_here();
}

void KILN_CALL c_push_classic(uint32_t style) {
    if (!in_frame() || !ImGui::GetCurrentContext()) return;
    style_push_classic(style);
}

const KilnUiChromeApi kTable = {
    {sizeof(KilnUiChromeApi), KILN_UI_CHROME_VERSION}, &c_begin, &c_end, &c_toasts, &c_hud, &c_set_options, &c_scale_here,
    &c_push_classic, &c_toasts_avoiding, &c_hud_layout,
};

}  // namespace

const KilnUiChromeApi* chrome_table() { return &kTable; }

float chrome_window_scale() {
    if (!in_frame() || !ImGui::GetCurrentContext() || g_open.empty() || g_open_frame != ImGui::GetFrameCount()) return 0;
    const ImVector<ImGuiWindowStackData>& stack = GImGui->CurrentWindowStack;
    for (auto o = g_open.rbegin(); o != g_open.rend(); ++o)
        for (const ImGuiWindowStackData& s : stack)
            if (s.Window == o->win) return o->scale;
    return 0;
}

// The player's GAME look (style.cpp's g_game): kiln.ui.theme's tokens as ImGui's style at the scale the player chose (the
// game's UI scale, or the display's DPI rule). Its palette (look_info's roles, Kiln's pages) stays the game's own colours,
// which the tokens come from. Plain ImGui text in it takes the controls' size (CONTROL, 21 units per em, as the design's
// controls): mod windows laid out for ImGui's small default text keep more of their contents in place than at the body's
// 24; Kiln's own pages set their sizes themselves. The game look's text and frame padding follow the em as push_look's.
void skin_game_look(ImGuiStyle& st, float dpi_scale) {
    const KilnUiTokens t = theme_tokens_now();
    const bool match = g_match.load(std::memory_order_relaxed);
    const float s = skin::look_scale(match, dpi_scale, theme_game_unit_pixels());
    // the game's regular face (else the overlay's default) sets how tall an em is for ImGui (font_metrics.h), as push_look
    ImFont* font = style_font(KILN_UI_FONT_GAME);
    ImGuiIO& io = ImGui::GetIO();
    const float em = font_em(font ? font : io.FontDefault ? io.FontDefault : io.Fonts->Fonts.Size ? io.Fonts->Fonts[0] : nullptr);
    theme_make_style(t, s, em, st);
    st.FontSizeBase = t.type[theme::type_index(KILN_TEXT_STYLE_UI_CONTROL)].size * em;
    g_built = {s, t.revision, match, true};
}

bool skin_look_stale(float dpi_scale) {
    if (!g_built.done) return true;
    const bool match = g_match.load(std::memory_order_relaxed);
    const float s = skin::look_scale(match, dpi_scale, theme_game_unit_pixels());
    return match != g_built.match || std::fabs(s - g_built.scale) > 1e-4f || theme_tokens_now().revision != g_built.revision;
}

}  // namespace kui
