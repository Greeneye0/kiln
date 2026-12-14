// SPDX-License-Identifier: MIT
// One kept 16 m chunk as regions.cpp hands it to kiln.build's kept_chunks (since 0.2.0-dev.33.2): its coordinates and what the
// game's own save regions said about it at the last save. build.cpp turns it into KilnBuildKeptChunk. Kept apart from
// internal.h so the host test of regions.cpp (which includes neither internal.h nor the ABI headers) can use it.
#pragma once
#include <cstdint>

namespace kb {
struct KeptChunk {
    int32_t chunk[3];    // chunk coordinates (cells / 32)
    bool base_known;     // the game's region list was read at the last save: in_base says something
    bool in_base;        // that list's entries save the chunk whole: Kiln adds no box for it
};
}  // namespace kb
