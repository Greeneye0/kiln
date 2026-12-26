// SPDX-License-Identifier: MIT
// A library row at the large sizes (list_row_fit.h): what gives way before a mod's name is cut.
#include <cstdio>
#include <string>
#include <string_view>

#include "../list_row_fit.h"

static int g_checks = 0, g_fail = 0;
#define CHECK(x) do { ++g_checks; if (!(x)) { ++g_fail; std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #x); } } while (0)

int main() {
    using klist::row_end;
    // a name that fits: the columns as designed (the badge's 147, the version's 54), so the normal size draws as before
    auto e = row_end(600, 200, 80, 147, 40, 54, 12);
    CHECK(e.badge == 147 && e.trailing == 54 && e.name == 600 - 147 - 12 - 54 - 12);
    e = row_end(600, 600 - 147 - 12 - 54 - 12, 80, 147, 40, 54, 12);
    CHECK(e.badge == 147 && e.trailing == 54);
    // a longer name takes the columns' slack first
    e = row_end(400, 250, 80, 147, 40, 54, 12);
    CHECK(e.badge == 80 && e.trailing == 40 && e.name == 400 - 80 - 12 - 40 - 12);
    // then the version's place
    e = row_end(400, 280, 80, 147, 40, 54, 12);
    CHECK(e.badge == 80 && e.trailing == 0 && e.name == 400 - 80 - 12);
    // and stays without it for a name longer still (cut then)
    e = row_end(400, 900, 80, 147, 40, 54, 12);
    CHECK(e.badge == 80 && e.trailing == 0 && e.name == 400 - 80 - 12);
    // no badge, no version: nothing taken
    e = row_end(300, 900, 0, 147, 0, 54, 12);
    CHECK(e.badge == 0 && e.trailing == 0 && e.name == 300);
    // no room at all: never negative
    e = row_end(50, 900, 80, 147, 40, 54, 12);
    CHECK(e.name == 0);

    // cut with "…": 10 px a byte, so "…" (three bytes) is 30
    auto m = [](std::string_view v) { return 10.0f * static_cast<float>(v.size()); };
    CHECK(klist::cut_to("Flame Altars", 120, m) == "Flame Altars");
    CHECK(klist::cut_to("Flame Altars", 110, m) == "Flame Al\xE2\x80\xA6");
    CHECK(klist::cut_to("Flame Altars", 90, m) == "Flame\xE2\x80\xA6");  // no space before the mark
    CHECK(klist::cut_to("Flame Altars", 30, m) == "\xE2\x80\xA6");
    CHECK(klist::cut_to("Flame Altars", 20, m).empty());
    const std::string utf = klist::cut_to("\xC3\xA9\xC3\xA9\xC3\xA9\xC3\xA9\xC3\xA9\xC3\xA9", 80, m);  // six e-acutes
    CHECK(utf == "\xC3\xA9\xC3\xA9\xE2\x80\xA6");  // never half a character

    std::printf("list_row_fit_test: %d checks, %d failed\n", g_checks, g_fail);
    return g_fail ? 1 : 0;
}
