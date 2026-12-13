// SPDX-License-Identifier: MIT
// The dynamic title and muted suffix share a UTF-8 caption and the same clip before the close button.
#include "../window_skin.h"
#include <cassert>
#include <cstdio>

namespace skin = kui::skin;
static_assert(sizeof(KilnUiChromeWindow) == 56 && offsetof(KilnUiChromeWindow, reserved) == 40);
static_assert(KILN_UI_CHROME_CLIP_CAPTION == 32u);

int main() {
    constexpr std::string_view caption = "Épée · 50% ✓";
    KilnUiChromeWindow w{};
    w.reserved[0] = std::string_view(" · 50% ✓").size();
    auto runs = skin::caption_runs(w, caption);
    assert(!runs.clip && runs.title == caption && runs.note.empty());
    w.flags = KILN_UI_CHROME_CLIP_CAPTION;
    runs = skin::caption_runs(w, caption);
    assert(runs.clip && runs.title == "Épée" && runs.note == " · 50% ✓");
    for (uint32_t n : {0u, 1u, 128u}) {
        w.reserved[0] = n;  // absent, mid-character, beyond caption
        runs = skin::caption_runs(w, caption);
        assert(runs.clip && runs.title == caption && runs.note.empty());
    }
    for (float width : {120.0f, 210.0f, 800.0f}) {
        const auto c = skin::chrome(width, 0, true, true);
        const float room = skin::caption_room(width, c.caption_x, true);
        assert(room == std::max(0.0f, width - c.min_width));
        assert(room == 0 || c.caption_x + room <= c.close.x0 - skin::units::kRowGap);
        assert(skin::caption_room(width, c.caption_x, false) >= room);
    }
    std::puts("window_title_test: 5 caption cases and 3 widths passed");
}
