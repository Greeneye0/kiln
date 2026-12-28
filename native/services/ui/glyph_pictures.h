// SPDX-License-Identifier: MIT
// kiln.internal.ui.glyphs' work (glyphs_internal.h): a letter's coverage out of Dear ImGui's font atlas. The atlas keeps its
// pixels in memory for its own later uploads, so nothing is read back from the card. Include imgui.h first; render thread, in
// a frame. tests/glyph_pictures_test.cpp runs it on a headless context.
#pragma once
#include <algorithm>
#include <climits>
#include <cmath>
#include <cstdint>

#include "font_metrics.h"
#include "glyphs_internal.h"
#include "imgui_internal.h"

namespace kui { bool in_frame(); }

namespace kui::glyphs {

inline constexpr uint32_t kMaxSide = 512;

// The part marked in the text field just drawn (UTF-8 bytes; equal: only the caret), while it takes the keys.
inline uint32_t KILN_CALL field_marked(uint32_t* from, uint32_t* to) {
    if (!in_frame() || !from || !to || !ImGui::IsItemActiveAsInputText()) return 0;
    const auto& state = GImGui->InputTextState;
    const int a = state.GetSelectionStart(), b = state.GetSelectionEnd();  // both the caret when nothing is marked
    *from = static_cast<uint32_t>(std::clamp(std::min(a, b), 0, state.TextLen));
    *to = static_cast<uint32_t>(std::clamp(std::max(a, b), 0, state.TextLen));
    return 1;
}

// Marks a part of the text field just drawn, past the end: the end. Keyboard focus takes effect on a later frame, so a field that
// does not take the keys yet, but did last, also takes its text anew from the caller then, as one step of its undo history.
// 0: the field was never typed in, ask again at the next frame.
inline uint32_t KILN_CALL field_mark(uint32_t from, uint32_t to) {
    if (!in_frame()) return 0;
    auto* state = ImGui::GetInputTextState(ImGui::GetItemID());
    if (!state) return 0;
    const int a = static_cast<int>(std::min<uint32_t>(from, INT_MAX)), b = static_cast<int>(std::min<uint32_t>(to, INT_MAX));
    if (ImGui::IsItemActiveAsInputText()) {
        state->SetSelection(std::min(a, state->TextLen), std::min(b, state->TextLen));
    } else {
        state->WantReloadUserBuf = true;
        state->ReloadSelectionStart = a, state->ReloadSelectionEnd = b;
    }
    state->CursorFollow = true;
    state->CursorAnimReset();
    return 1;
}

// The next multi-line text field breaks its long lines at its edge (ImGuiInputTextFlags_WordWrap), for this frame.
inline int g_wrap_frame = -1;
inline uint32_t KILN_CALL field_wrap() {
    if (!in_frame()) return 0;
    g_wrap_frame = ImGui::GetFrameCount();
    return 1;
}
inline ImGuiInputTextFlags take_wrap() {
    const bool wrap = g_wrap_frame >= 0 && g_wrap_frame == ImGui::GetFrameCount();
    g_wrap_frame = -1;
    return wrap ? ImGuiInputTextFlags_WordWrap : ImGuiInputTextFlags_None;
}

// One letter of `font` at `pixels` (Dear ImGui's size). False: the font lacks it, or its atlas has no pixels now.
// *fits false: its picture needs more than `room` bytes, nothing was written.
inline bool read_one(ImFont* font, float pixels, KilnGlyphPicture& out, uint8_t* to, uint32_t room, bool* fits) {
    *fits = true;
    if (!font || out.codepoint > IM_UNICODE_CODEPOINT_MAX) return false;
    ImFontBaked* baked = font->GetFontBaked(pixels);
    if (!baked) return false;
    const ImFontGlyph* g = baked->FindGlyphNoFallback(static_cast<ImWchar>(out.codepoint));
    if (!g) return false;
    const float k = baked->Size > 0 ? pixels / baked->Size : 1.f;
    out.flags = KILN_GLYPH_FOUND;
    out.advance = g->AdvanceX * k;
    out.left = g->X0 * k, out.top = g->Y0 * k;
    out.width = out.height = 0;
    if (!g->Visible) return true;
    const ImTextureData* tex = font->OwnerAtlas ? font->OwnerAtlas->TexData : nullptr;
    if (!tex || !tex->Pixels || tex->Width <= 0 || tex->Height <= 0) return false;
    const int sx = static_cast<int>(std::lround(g->U0 * tex->Width)), sy = static_cast<int>(std::lround(g->V0 * tex->Height));
    const int sw = static_cast<int>(std::lround(g->U1 * tex->Width)) - sx, sh = static_cast<int>(std::lround(g->V1 * tex->Height)) - sy;
    const long w = std::lround((g->X1 - g->X0) * k), h = std::lround((g->Y1 - g->Y0) * k);
    if (sx < 0 || sy < 0 || sw <= 0 || sh <= 0 || sx + sw > tex->Width || sy + sh > tex->Height) return false;
    if (w <= 0 || h <= 0 || w > static_cast<long>(kMaxSide) || h > static_cast<long>(kMaxSide)) return true;
    const uint32_t bytes = static_cast<uint32_t>(w * h);
    if (bytes > room) {
        *fits = false;
        return true;
    }
    const int bpp = tex->BytesPerPixel, alpha = bpp - 1;  // RGBA32: the alpha; Alpha8: the only byte
    // the atlas can hold a letter wider than it is drawn (oversampling): the mean of what falls on each pixel
    for (long y = 0; y < h; ++y) {
        const int y0 = sy + static_cast<int>(y * sh / h), y1 = std::max(y0 + 1, sy + static_cast<int>((y + 1) * sh / h));
        for (long x = 0; x < w; ++x) {
            const int x0 = sx + static_cast<int>(x * sw / w), x1 = std::max(x0 + 1, sx + static_cast<int>((x + 1) * sw / w));
            uint32_t sum = 0;
            for (int v = y0; v < y1; ++v)
                for (int u = x0; u < x1; ++u) sum += tex->Pixels[(static_cast<size_t>(v) * tex->Width + u) * bpp + alpha];
            to[y * w + x] = static_cast<uint8_t>(sum / static_cast<uint32_t>((y1 - y0) * (x1 - x0)));
        }
    }
    out.width = static_cast<uint32_t>(w), out.height = static_cast<uint32_t>(h);
    out.flags |= KILN_GLYPH_INK;
    return true;
}

// `font`: the one asked for (null: not here); `other`: where its missing letters come from.
inline KilnResult read(ImFont* font, ImFont* other, float em, KilnGlyphPicture* glyphs, uint32_t count, uint8_t* coverage,
                       uint32_t capacity, uint32_t* done, float line[2]) {
    if (!glyphs || !coverage || !done || !line || !count || count > 4096 || !std::isfinite(em) || em < 4 || em > 128)
        return KILN_ERR_INVALID_ARGUMENT;
    *done = 0;
    ImFont* first = font ? font : other;
    if (!first) return KILN_ERR_UNAVAILABLE;
    const float pixels = std::round(em * font_em(first));
    ImFontBaked* baked = first->GetFontBaked(pixels);
    if (!baked) return KILN_ERR_UNAVAILABLE;
    line[0] = baked->Ascent, line[1] = pixels;
    const float base = baked->Ascent;
    uint32_t used = 0;
    for (uint32_t i = 0; i < count; ++i) {
        KilnGlyphPicture& g = glyphs[i];
        g = {g.codepoint, 0, 0, 0, 0, 0, 0, used};
        bool fits = true;
        bool here = font && read_one(font, pixels, g, coverage + used, capacity - used, &fits);
        if (!here && other && other != font) {
            const float size = std::round(em * font_em(other));
            here = read_one(other, size, g, coverage + used, capacity - used, &fits);
            if (here) {
                g.flags |= KILN_GLYPH_OTHER_FACE;
                g.top += base - other->GetFontBaked(size)->Ascent;  // on the same base line
            }
        }
        if (!here) g.flags = 0;
        if (!fits) {
            if (!used) return KILN_ERR_BUFFER_TOO_SMALL;
            return KILN_OK;
        }
        used += g.width * g.height;
        *done = i + 1;
    }
    return KILN_OK;
}

// `cut`: bold or italic; a font without it draws its `regular` letters, and says that they are another face's.
inline KilnResult read_cut(ImFont* cut, ImFont* regular, ImFont* other, float em, KilnGlyphPicture* glyphs, uint32_t count,
                           uint8_t* coverage, uint32_t capacity, uint32_t* done, float line[2]) {
    const KilnResult r = read(cut ? cut : regular, other, em, glyphs, count, coverage, capacity, done, line);
    if (r == KILN_OK && !cut)
        for (uint32_t i = 0; i < *done; ++i)
            if (glyphs[i].flags) glyphs[i].flags |= KILN_GLYPH_OTHER_FACE;
    return r;
}

}  // namespace kui::glyphs
