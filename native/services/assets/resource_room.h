// SPDX-License-Identifier: MIT
// kiln.assets: room for the game's resource data (docs/re/resources.md, section 9). The game reserves one area of a fixed size
// (490 MiB on every build so far) for the resource data it unpacks at its start and never compares the data with it: a .kfc
// that data mods made larger is written past the area's end, and the start ends there. Here is what needs no game: how far the
// game will write, read from the .kfc, and the change of the area. hooks.cpp calls both right before the game's resource init.
// Standard C++ only (tests/test_resource_room.cpp).
#pragma once
#include <algorithm>
#include <cstdint>
#include <cstring>
#include <string>
#include <vector>

namespace ka::room {

constexpr uint64_t kUsualRoom = 490ull << 20;  // for the text on a build whose own number Kiln can't read, never for a decision
constexpr uint64_t kMargin = 16ull << 20;      // beyond what the data needs
constexpr uint64_t kStep = 1ull << 20;         // a new area is a multiple of this
constexpr uint64_t kMost = 64ull << 30;        // data that says it needs more is a damaged file
constexpr uint32_t kMaxStreams = 256;          // a resource names its stream with one byte
constexpr uint32_t kMaxChunks = 1u << 20;

/// Reads bytes [at, at + n) of the .kfc; false when it can't.
class Source {
   public:
    virtual ~Source() = default;
    virtual uint64_t size() = 0;
    virtual bool read(uint64_t at, void* out, size_t n) = 0;
};

struct Need {
    uint64_t bytes = 0;  // how far into its area the game writes
    std::string why;     // not empty: the file is not what Kiln knows, bytes says nothing
};

/// The game's own sums over the .kfc (KFC4): stream i goes to the end of the streams before it, each of its chunks to a
/// place inside it.
inline Need needed(Source& f) {
    const uint64_t size = f.size();
    uint32_t header[0x90 / 4];
    if (size < sizeof header || !f.read(0, header, sizeof header)) return {0, "it is cut off or can't be read"};
    if (std::memcmp(header, "KFC4", 4) != 0) return {0, "it is not a KFC4 file"};
    const uint64_t tables = header[1];  // the game reads only this much, even when there is padding on disk
    if (tables < sizeof header || tables > size) return {0, "its table size is invalid"};
    // A table {i32 offset from here, u32 count} of n-byte entries at `at`; false when it does not lie in the file.
    const auto table = [&](uint64_t at, uint32_t n, uint32_t most, uint64_t* first, uint32_t* count) {
        const uint32_t rel = header[at / 4];
        *count = header[at / 4 + 1];
        *first = at + rel;
        return rel <= INT32_MAX && *count && *count <= most && *first >= sizeof header && *first <= tables &&
               uint64_t(*count) * n <= tables - *first;
    };
    uint64_t streams_at = 0, chunks_at = 0;
    uint32_t streams = 0, chunks = 0;
    if (!table(0x30, 20, kMaxStreams, &streams_at, &streams)) return {0, "its list of resource streams is damaged"};
    if (!table(0x88, 20, kMaxChunks, &chunks_at, &chunks)) return {0, "its list of resource chunks is damaged"};
    if (streams_at < chunks_at + chunks * 20ull && chunks_at < streams_at + streams * 20ull)
        return {0, "its resource lists overlap"};
    std::vector<uint32_t> s(size_t(streams) * 5), c(size_t(chunks) * 5);
    if (!f.read(streams_at, s.data(), s.size() * 4) || !f.read(chunks_at, c.data(), c.size() * 4)) return {0, "it can't be read"};
    uint64_t start = 0, need = 0;
    std::vector<bool> used(chunks);  // a damaged index must not send us through the same million chunks 256 times
    for (uint32_t i = 0; i < streams; ++i) {
        const uint64_t raw = s[i * 5], first = s[i * 5 + 3], count = s[i * 5 + 4];
        if ((raw && !count) || first + count > chunks) return {0, "a resource stream names chunks that are not there"};
        for (uint64_t k = first; k < first + count; ++k) {
            if (used[k]) return {0, "its resource streams share chunks"};
            used[k] = true;
            const uint64_t end = uint64_t(c[k * 5 + 3]) + c[k * 5 + 4];
            if (end > raw) return {0, "a resource chunk ends behind its stream"};
            need = std::max(need, start + end);
        }
        start += raw;
    }
    if (need > kMost) return {0, "it says that it needs " + std::to_string(need) + " bytes"};
    return {need, {}};
}

inline uint64_t new_size(uint64_t need) { return (need + kMargin + kStep - 1) / kStep * kStep; }

struct Region {
    uintptr_t base = 0;   // of the run of like pages
    uint64_t size = 0;    // from base
    uintptr_t alloc = 0;  // start of the allocation, 0 when free
    bool free = false, plain = false;  // plain: committed private read-write memory
};

/// The operating system's calls; hooks.cpp has VirtualQuery / VirtualAlloc / VirtualFree, the test a map.
class Memory {
   public:
    virtual ~Memory() = default;
    virtual bool query(uintptr_t at, Region* out) = 0;
    virtual uintptr_t alloc(uintptr_t at, uint64_t size) = 0;  // reserved and committed; at 0: anywhere. 0 when refused
    virtual bool release(uintptr_t at) = 0;                    // a whole allocation
    virtual bool decommit(uintptr_t at, uint64_t size) = 0;    // keeps the addresses
};

struct Made {
    uintptr_t at = 0;
    uint64_t size = 0;
    std::string why;  // not empty: no more room than before; at and size are what the game gets all the same
};

/// Both callers keep the original address for VirtualFree at shutdown. Never let another allocation take that address.
/// Secure one contiguous replacement first (VirtualProtect needs a single reservation), preferably next to the original
/// for near allocations. Only then return the old commit. The replacement lives for the process, like the resource service.
inline Made make(Memory& m, uintptr_t at, uint64_t have, uint64_t need) {
    if (need <= have) return {at, have, {}};
    Region r, next;
    if (!at || !have || have > UINTPTR_MAX - at || !m.query(at, &r) || r.free || !r.plain || r.base != at ||
        r.alloc != at || r.size != have || !m.query(at + have, &next) || next.alloc == at)
        return {at, have, "the game's area is not the memory Kiln expects"};
    const uint64_t want = new_size(need);
    uintptr_t p = next.free && next.size >= want ? m.alloc(at + have, want) : 0;
    if (!p) p = m.alloc(0, want);
    if (!p) return {at, have, "Windows gave no memory for it"};
    if (!m.decommit(at, have)) {
        m.release(p);
        return {at, have, "Windows could not return the game's unused memory"};
    }
    return {p, want, {}};
}

/// 513802240 as "513,802,240".
inline std::string digits(uint64_t n) {
    std::string s = std::to_string(n);
    for (size_t i = s.size(); i > 3;) s.insert(i -= 3, 1, ',');
    return s;
}

}  // namespace ka::room
