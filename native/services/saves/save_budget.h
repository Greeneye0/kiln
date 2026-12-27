// SPDX-License-Identifier: MIT
// The game's world-save buffer and its count of failed tries (docs/re/saves.md, "The save buffer" and "Retries").
// Portable: native/services/saves/tests/save_budget_test.cpp.
#pragma once
#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <vector>

namespace ksaves {

// A world write's result when the container ran out of the buffer: the game's "eof reached" (KeenResult, client 27410447
// 0x8a3f90).
inline constexpr uint8_t kResultBufferFull = 11;  // kiln-game-value: kept: KeenResult "eof reached", a result code

struct WorldSize {
    uint64_t bytes = 0;         // the whole container: what it takes of the buffer
    uint32_t records = 0;       // the bases' records (terrain and water): the blobs "base00", "base01", ...
    uint64_t record_bytes = 0;
};

// The size of a world file the game wrote and what its bases' records take of it. False for anything this reader does
// not know (not a container, or a header, directory, name or blob out of bounds): nothing is reported then. Reads the
// header and the directory only.
inline bool read_world_size(const std::filesystem::path& file, WorldSize* out) {
    std::ifstream in(file, std::ios::binary | std::ios::ate);
    if (!in) return false;
    const auto end = static_cast<std::streamoff>(in.tellg());
    // kiln-game-value: kept: the SV2C header of the file the game writes (docs/re/saves.md, "The save buffer")
    uint8_t head[0x30]{};
    if (end < static_cast<std::streamoff>(sizeof head)) return false;
    const auto size = static_cast<uint64_t>(end);
    in.seekg(0);
    if (!in.read(reinterpret_cast<char*>(head), sizeof head) || std::memcmp(head, "SV2C", 4) != 0) return false;
    const auto u32 = [](const uint8_t* p) {
        uint32_t v = 0;
        std::memcpy(&v, p, 4);
        return v;
    };
    // kiln-game-value: kept: the file's size, its directory's offset and blob count in that header; all checked below
    const uint32_t stored = u32(head + 0x08), at = u32(head + 0x28), count = u32(head + 0x2C);
    // The directory ends the container: 40 bytes, then 20 bytes a blob {name offset from the entry, name length, blob
    // offset, blob size, checksum}, then the names. The directory's offset counts from its own field at +0x28, which is
    // where the 40 bytes come from: the entries begin at `blobs_end`, the next multiple of 16 after the last blob, and that
    // blob always reaches past `at`.
    constexpr uint64_t kLead = 40, kEntry = 20, kMaxDirectory = 1u << 20;
    const uint64_t blobs_end = at + kLead;
    if (stored != size || blobs_end < sizeof head || at >= size) return false;
    const uint64_t length = size - at;
    if (length > kMaxDirectory || length < kLead || count > (length - kLead) / kEntry) return false;
    std::vector<uint8_t> dir(static_cast<size_t>(length));
    in.seekg(at);
    if (!in.read(reinterpret_cast<char*>(dir.data()), static_cast<std::streamsize>(length))) return false;
    WorldSize w{size, 0, 0};
    for (uint32_t i = 0; i < count; ++i) {
        const uint64_t e = kLead + kEntry * i;
        const uint64_t name = e + u32(&dir[e]), letters = u32(&dir[e + 4]);
        const uint64_t offset = u32(&dir[e + 8]), bytes = u32(&dir[e + 12]);
        if (name > length || letters > length - name || offset + bytes > blobs_end) return false;
        const uint8_t* n = dir.data() + name;
        if (letters > 4 && std::memcmp(n, "base", 4) == 0 &&
            std::all_of(n + 4, n + letters, [](uint8_t c) { return c >= '0' && c <= '9'; })) {
            ++w.records;
            w.record_bytes += bytes;
        }
    }
    *out = w;
    return true;
}

// 7..10 when a world takes more than 70 % of the buffer (the step of ten percent it is in), else 0.
inline int fill_step(uint64_t bytes, uint64_t buffer) {
    if (!buffer || bytes * 10 <= buffer * 7) return 0;
    return static_cast<int>(std::min<uint64_t>(bytes * 10 / buffer, 10));
}

// Whether this world's size is to be said: the first save in each step above 70 %; a world back under it starts over.
inline bool say_fill(int& said, uint64_t bytes, uint64_t buffer) {
    const int step = fill_step(bytes, buffer);
    if (!step) said = 0;
    if (step <= said) return false;
    said = step;
    return true;
}

// The game counts failed world writes in one number that only a new hosting session sets back, so its few retries have
// to last the whole session, however many saves worked in between. With no save running or pending (state 0, flags
// bit 0 clear), no failure standing (bit 3 clear: it stays set once the game has given up, also when the last tries failed
// before anything was written) and the last world write worked, Kiln sets it back to 0. A count outside 1..limit is not
// this count.
inline bool give_retries_back(uint8_t state, uint8_t flags, uint64_t counted, uint64_t limit, bool last_write_worked) {
    return last_write_worked && state == 0 && !(flags & (1 | 8)) && counted >= 1 && counted <= limit;
}

}  // namespace ksaves
