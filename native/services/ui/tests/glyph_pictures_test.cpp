// SPDX-License-Identifier: MIT
// Letters as pictures (glyph_pictures.h, kiln.internal.ui.glyphs) on a headless Dear ImGui context under ASan/UBSan: the
// coverage is what the font atlas holds for the letter, spaces have none, a letter the font lacks comes from the other font or
// is not found, letters that do not fit are left for the next call, and wrong arguments write nothing.
#include "imgui.h"
#include "imgui_internal.h"

#include <cstdio>
#include <cstring>
#include <vector>

#include "../glyph_pictures.h"

static int g_fail = 0, g_checks = 0;
#define CHECK(cond)                                                     \
    do {                                                                \
        ++g_checks;                                                     \
        if (!(cond)) {                                                  \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); \
            ++g_fail;                                                   \
        }                                                               \
    } while (0)

namespace kui { bool in_frame() { return GImGui && GImGui->WithinFrameScope; } }

// The text window's field: what is marked is read while it takes the keys; after a button changed the text it comes back with the
// new text and mark, and undo gives the old text back.
static void fields() {
    char text[64] = "one two";
    uint32_t from = 9, to = 9, marked = 0, set = 0;
    ImGuiIO& io = ImGui::GetIO();
    auto frame = [&](bool focus, int mark_from = -1, int mark_to = 0) {
        ImGui::NewFrame();
        ImGui::Begin("w");
        if (focus) ImGui::SetKeyboardFocusHere();
        ImGui::InputTextMultiline("##f", text, sizeof text);
        marked = kui::glyphs::field_marked(&from, &to);
        if (mark_from >= 0) set = kui::glyphs::field_mark(static_cast<uint32_t>(mark_from), static_cast<uint32_t>(mark_to));
        ImGui::Button("b");
        CHECK(kui::glyphs::field_marked(&from, &to) == 0);  // the last thing drawn is no field
        ImGui::End();
        ImGui::Render();
    };
    CHECK(kui::glyphs::field_marked(&from, &to) == 0 && kui::glyphs::field_mark(0, 1) == 0);  // outside a frame
    frame(true, 0, INT_MAX);
    CHECK(!set && !marked);  // it has no keys yet
    frame(false);
    frame(false, INT_MAX, INT_MAX);
    CHECK(set && marked);
    frame(false, 4, 7);
    CHECK(marked && from == 7 && to == 7);  // the caret at the end
    frame(false);
    CHECK(marked && from == 4 && to == 7);
    // a button takes the keys and changes the text
    ImGui::ClearActiveID();
    std::snprintf(text, sizeof text, "one [b]two[/b]");
    frame(true, 7, 10);
    CHECK(set && !marked);
    frame(false);
    frame(false);
    CHECK(marked && from == 7 && to == 10 && !std::strcmp(text, "one [b]two[/b]"));
    io.AddKeyEvent(ImGuiMod_Ctrl, true);
    io.AddKeyEvent(ImGuiKey_Z, true);
    for (int i = 0; i < 4; ++i) frame(false);
    CHECK(!std::strcmp(text, "one two"));
    io.AddKeyEvent(ImGuiKey_Z, false);
    io.AddKeyEvent(ImGuiMod_Ctrl, false);
    frame(false);
    CHECK(kui::glyphs::field_wrap() == 0 && kui::glyphs::take_wrap() == 0);  // outside a frame
    ImGui::NewFrame();
    CHECK(kui::glyphs::take_wrap() == 0 && kui::glyphs::field_wrap() == 1);
    CHECK(kui::glyphs::take_wrap() == ImGuiInputTextFlags_WordWrap && kui::glyphs::take_wrap() == 0);  // the next field only
    CHECK(kui::glyphs::field_wrap() == 1);
    ImGui::Render();
    ImGui::NewFrame();
    CHECK(kui::glyphs::take_wrap() == 0);
    ImGui::Render();
}

int main() {
    ImGui::CreateContext();
    ImGuiIO& io = ImGui::GetIO();
    io.IniFilename = nullptr;
    io.BackendFlags |= ImGuiBackendFlags_RendererHasTextures;
    io.DisplaySize = ImVec2(800, 600);
    ImFont* all = io.Fonts->AddFontDefault();
    // a font without most letters
    ImFontConfig few;
    static const ImWchar not_b[] = {'B', 'B', 0};
    few.GlyphExcludeRanges = not_b;
    ImFont* no_b = io.Fonts->AddFontDefault(&few);
    ImGui::NewFrame();

    std::vector<uint8_t> room(64 * 1024, 0xEE);
    uint32_t done = 0;
    float line[2] = {};
    KilnGlyphPicture g[4] = {{.codepoint = 'A'}, {.codepoint = ' '}, {.codepoint = 'B'}, {.codepoint = 0x4E2D}};
    CHECK(kui::glyphs::read(all, all, 26, g, 4, room.data(), static_cast<uint32_t>(room.size()), &done, line) == KILN_OK);
    CHECK(done == 4 && line[0] > 0 && line[1] >= line[0]);
    CHECK((g[0].flags & (KILN_GLYPH_FOUND | KILN_GLYPH_INK)) == (KILN_GLYPH_FOUND | KILN_GLYPH_INK));
    CHECK(g[0].width > 0 && g[0].height > 0 && g[0].advance > 0 && g[0].offset == 0);
    CHECK(g[1].flags == KILN_GLYPH_FOUND && g[1].width == 0 && g[1].advance > 0);
    CHECK(g[2].offset == g[0].width * g[0].height);
    CHECK(g[3].flags == 0 && g[3].width == 0);
    uint32_t ink = 0;
    for (uint32_t i = 0; i < g[0].width * g[0].height; ++i) ink += room[i];
    CHECK(ink > 255);
    CHECK(room[g[2].offset + g[2].width * g[2].height] == 0xEE);  // nothing behind the last letter

    // the same letter from the other font, on the same line
    KilnGlyphPicture b[2] = {{.codepoint = 'A'}, {.codepoint = 'B'}};
    CHECK(kui::glyphs::read(no_b, all, 26, b, 2, room.data(), static_cast<uint32_t>(room.size()), &done, line) == KILN_OK && done == 2);
    CHECK(!(b[0].flags & KILN_GLYPH_OTHER_FACE) && (b[1].flags & KILN_GLYPH_OTHER_FACE) && (b[1].flags & KILN_GLYPH_INK));
    CHECK(b[1].width == g[2].width && std::fabs(b[1].top - g[2].top) < 1.01f);
    // the font is not here at all: every letter from the other one, and it says so
    CHECK(kui::glyphs::read(nullptr, all, 26, b, 2, room.data(), static_cast<uint32_t>(room.size()), &done, line) == KILN_OK);
    CHECK((b[0].flags & KILN_GLYPH_OTHER_FACE) && (b[1].flags & KILN_GLYPH_OTHER_FACE));

    // a font without this cut: its regular letters, marked as another face's; without both the other font as before
    CHECK(kui::glyphs::read_cut(nullptr, no_b, all, 26, b, 2, room.data(), static_cast<uint32_t>(room.size()), &done, line) == KILN_OK && done == 2);
    CHECK(b[0].flags == (KILN_GLYPH_FOUND | KILN_GLYPH_INK | KILN_GLYPH_OTHER_FACE) && b[0].width == g[0].width);
    CHECK(kui::glyphs::read_cut(no_b, all, all, 26, b, 1, room.data(), static_cast<uint32_t>(room.size()), &done, line) == KILN_OK);
    CHECK(!(b[0].flags & KILN_GLYPH_OTHER_FACE));

    // no room for the second letter: the first is there, the caller asks again
    const uint32_t first = b[0].width * b[0].height;
    CHECK(kui::glyphs::read(all, all, 26, b, 2, room.data(), first + 1, &done, line) == KILN_OK && done == 1);
    CHECK(kui::glyphs::read(all, all, 26, b, 2, room.data(), first - 1, &done, line) == KILN_ERR_BUFFER_TOO_SMALL && done == 0);

    CHECK(kui::glyphs::read(all, all, 3, b, 2, room.data(), 100, &done, line) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(kui::glyphs::read(all, all, 26, b, 0, room.data(), 100, &done, line) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(kui::glyphs::read(all, all, 26, nullptr, 1, room.data(), 100, &done, line) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(kui::glyphs::read(nullptr, nullptr, 26, b, 1, room.data(), 100, &done, line) == KILN_ERR_UNAVAILABLE);

    // every size a sign uses, and a code point far outside
    for (float em = 4; em <= 128; em += 4) {
        KilnGlyphPicture w{.codepoint = 'W'}, far{.codepoint = 0x7FFFFFFF};
        CHECK(kui::glyphs::read(all, all, em, &w, 1, room.data(), static_cast<uint32_t>(room.size()), &done, line) == KILN_OK && w.width > 0);
        CHECK(kui::glyphs::read(all, all, em, &far, 1, room.data(), static_cast<uint32_t>(room.size()), &done, line) == KILN_OK && far.flags == 0);
    }
    ImGui::Render();
    fields();
    for (ImTextureData* tex : ImGui::GetPlatformIO().Textures) tex->SetStatus(ImTextureStatus_Destroyed);
    ImGui::DestroyContext();
    std::printf("glyph_pictures_test: %d checks, %d failed\n", g_checks, g_fail);
    return g_fail ? 1 : 0;
}
