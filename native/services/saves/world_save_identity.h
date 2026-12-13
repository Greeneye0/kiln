// SPDX-License-Identifier: MIT
#pragma once

#include <cstdint>
#include <cstring>

namespace kiln::saves {

struct WorldFileHeader {
    uint8_t guid[16]{};
    uint32_t revision = 0, unix_s = 0;
};

// A hosted slot can have files in several Steam accounts' folders. Equal revisions alone do not identify the save.
inline bool matches_world(const WorldFileHeader& file, const uint8_t (&saved)[16], uint32_t revision) {
    return file.revision == revision && std::memcmp(file.guid, saved, 16) == 0;
}

inline uint32_t exact_world_time(const WorldFileHeader& file, const uint8_t (&saved)[16], uint32_t revision) {
    return matches_world(file, saved, revision) ? file.unix_s : 0;
}

}  // namespace kiln::saves
