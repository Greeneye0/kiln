// SPDX-License-Identifier: MIT
// What a library row's right end keeps beside the name (Kiln 1.0, the large sizes): the state badge's and the version's
// columns stand as designed while the name fits; a longer name takes their slack, then the version's place (the mod's
// details say it too), and is cut with "…" only then. Header only, so tests/list_row_fit_test.cpp builds it on the host.
#pragma once
#include <algorithm>
#include <cstddef>
#include <string>
#include <string_view>

namespace klist {

struct RowEnd {
    float badge = 0;     // the badge's column (0: none)
    float trailing = 0;  // the version's column (0: none, or it gave way)
    float name = 0;      // the room left for the name and the line under it
};

// `room`: from the name's start to the row's inner right edge. `name`: the whole name's width. `badge` and `trailing`: the
// drawn widths (0: none); `badge_col` and `trailing_col`: the designed columns. `gap`: between columns.
inline RowEnd row_end(float room, float name, float badge, float badge_col, float trailing, float trailing_col, float gap) {
    auto of = [&](float b, float t) {
        return RowEnd{b, t, std::max(0.0f, room - (b > 0 ? b + gap : 0) - (t > 0 ? t + gap : 0))};
    };
    const RowEnd designed = of(badge > 0 ? std::max(badge, badge_col) : 0, trailing > 0 ? std::max(trailing, trailing_col) : 0);
    if (name <= designed.name) return designed;
    const RowEnd tight = of(badge, trailing);
    if (name <= tight.name) return tight;
    return of(badge, 0);
}

// `s`, or its longest start (cut between characters, no space left before the mark) that fits `max_px` with "…" after it;
// empty where not even "…" fits.
template <typename Measure>
std::string cut_to(std::string_view s, float max_px, Measure measure) {
    if (measure(s) <= max_px) return std::string(s);
    const auto with_mark = [&](size_t n) {
        while (n > 0 && n < s.size() && (static_cast<unsigned char>(s[n]) & 0xC0) == 0x80) --n;
        while (n > 0 && s[n - 1] == ' ') --n;
        return std::string(s.substr(0, n)) + "\xE2\x80\xA6";
    };
    size_t lo = 0, hi = s.size();
    while (lo < hi) {
        const size_t mid = (lo + hi + 1) / 2;
        if (measure(with_mark(mid)) <= max_px) lo = mid;
        else hi = mid - 1;
    }
    std::string t = with_mark(lo);
    return measure(t) <= max_px ? t : std::string();
}

}  // namespace klist
