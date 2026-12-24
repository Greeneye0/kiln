// SPDX-License-Identifier: MIT
// A signature's one place in the game's code, searched by the byte of it that the code has least often. Most signatures
// begin with 48 or 4C, which is about every twelfth byte of the code: looking for that first byte stops millions of
// times per search, and a mod that looks for many signatures held the start for seconds.
// No Windows dependencies: the host test runs it beside the plain search.
#pragma once
#include <array>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <vector>

namespace hot::rare {

using Counts = std::array<uint32_t, 256>;

inline Counts Count(const uint8_t* text, size_t size)
{
    Counts counts{};
    for (size_t i = 0; i < size; ++i) ++counts[text[i]];
    return counts;
}

// The only place in [text, text + size) where pat (-1 = any byte) matches; null when there is none, and null with *more
// set when there are several. `counts` only decides which byte is looked for, never what is found. A pattern of nothing
// but -1 matches nowhere.
inline const uint8_t* FindOnly(const uint8_t* text, size_t size, const std::vector<int>& pat, const Counts& counts, bool* more)
{
    *more = false;
    const size_t n = pat.size();
    size_t at = n; // the rarest byte's place in the pattern
    for (size_t k = 0; k < n; ++k)
        if (pat[k] >= 0 && (at == n || counts[static_cast<uint8_t>(pat[k])] < counts[static_cast<uint8_t>(pat[at])])) at = k;
    if (at == n || n > size) return nullptr;
    const uint8_t* found = nullptr;
    const uint8_t* const end = text + (size - n) + at + 1; // past the last place that byte can have
    for (const uint8_t* p = text + at; p < end; ++p) {
        p = static_cast<const uint8_t*>(std::memchr(p, pat[at], static_cast<size_t>(end - p)));
        if (!p) break;
        const uint8_t* start = p - at;
        size_t k = 0;
        while (k < n && (pat[k] < 0 || start[k] == pat[k])) ++k;
        if (k < n) continue;
        if (found) return *more = true, nullptr;
        found = start;
    }
    return found;
}

} // namespace hot::rare
