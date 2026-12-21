// SPDX-License-Identifier: MIT
// Host tests of the sites that move a list out of a resource into Kiln's near memory (resource_read.h note_moved_list). A test
// without kiln.gamedata records the notes here; covered() asks of them what config_add_bytes asks of its blocks: the list a
// header names now lies whole inside one block noted for that header (so a view of the resource holding the header reads it).
// gd_variant_slots_test reads such blocks through the real notes and a real view.
#pragma once

#include <cstdint>
#include <cstring>
#include <vector>

#include "../resource_read.h"

namespace moved_lists {

struct Note {
    uintptr_t at;
    size_t n;
    uintptr_t header;
};
inline std::vector<Note> notes;
inline void record(uintptr_t at, size_t n, uintptr_t header) {
    if (at && n) notes.push_back({at, n, header});
}
// Records the notes while it lives; the notes the build had (the real ones, where kiln.gamedata is linked) are put back after.
struct Recording {
    decltype(kc::gd::moved_list_note) was = kc::gd::moved_list_note;
    Recording() {
        notes.clear();
        kc::gd::moved_list_note = &record;
    }
    ~Recording() { kc::gd::moved_list_note = was; }
    Recording(const Recording&) = delete;
    Recording& operator=(const Recording&) = delete;
};
// [data, data + bytes) lies whole inside one block noted for `header`
inline bool in_block(uintptr_t header, uintptr_t data, size_t bytes) {
    for (const Note& x : notes)
        if (x.header == header && data >= x.at && data - x.at <= x.n && bytes <= x.n - (data - x.at)) return true;
    return false;
}
// The list the 8-byte header at `header` names (a self-relative offset and a count of `element`-byte elements), in memory now.
inline bool covered(uintptr_t header, size_t element) {
    int32_t rel = 0;
    uint32_t n = 0;
    std::memcpy(&rel, reinterpret_cast<const void*>(header), 4);
    std::memcpy(&n, reinterpret_cast<const void*>(header + 4), 4);
    return rel && n && in_block(header, header + static_cast<intptr_t>(rel), static_cast<size_t>(n) * element);
}
// What a view of the resource [begin, begin + size) reads of the list the 8-byte header at `header` names (`element`-byte elements):
// true when the list lies whole inside the resource, or inside one block noted for a header that lies whole inside the resource
// (config_add_bytes' answer). A list in Kiln's nested copies (the crafting menu) has its own header in another copy, outside the
// resource: it is read only when it is noted with a header of the resource its chain starts from.
inline bool view_reads(uintptr_t begin, size_t size, uintptr_t header, size_t element) {
    int32_t rel = 0;
    uint32_t n = 0;
    std::memcpy(&rel, reinterpret_cast<const void*>(header), 4);
    std::memcpy(&n, reinterpret_cast<const void*>(header + 4), 4);
    if (!rel || !n) return false;
    const uintptr_t data = header + static_cast<intptr_t>(rel);
    const size_t bytes = static_cast<size_t>(n) * element;
    if (data >= begin && data - begin <= size && bytes <= size - (data - begin)) return true;
    for (const Note& x : notes)
        if (x.header >= begin && x.header - begin <= size && 8 <= size - (x.header - begin) && data >= x.at && data - x.at <= x.n &&
            bytes <= x.n - (data - x.at))
            return true;
    return false;
}

}  // namespace moved_lists
