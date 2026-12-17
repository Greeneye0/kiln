// SPDX-License-Identifier: MIT
// The game's v6 voxel record, docs/re/build.md §§12 and 16. Pure transform over owned bytes.
// The reader supplies the game's block decoder and copies baked bricks on the saving thread.
#pragma once
#include <algorithm>
#include <array>
#include <bit>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <list>
#include <optional>
#include <span>
#include <unordered_map>
#include <vector>
#define XXH_INLINE_ALL
#include "../../third_party/xxhash/xxhash.h"

namespace kb::voxel_save {
using Bytes = std::vector<uint8_t>;
using View = std::span<const uint8_t>;
using Brick = std::array<int32_t, 3>; // 8-cell brick coordinates
using Cells = std::array<uint16_t, 512>;
using Sizes = std::array<std::array<float, 3>, 6>; // original.sizes, indexed by altar level
constexpr size_t header_size = 1 + 256 * 16;

struct Box {
    float lo[4], hi[4]; // fourth lanes are padding
    bool touches(const Brick& brick) const {
        for (int a = 0; a < 3; ++a) {
            const int start = brick[a] * 4;
            if (start > hi[a] || start + 4 < lo[a]) return false;
        }
        return true;
    }
    bool same(const Box& other) const {
        for (int a = 0; a < 3; ++a)
            if (lo[a] != other.lo[a] || hi[a] != other.hi[a]) return false;
        return true;
    }
};

inline std::optional<Box> original_zone(const Box& zone, const Sizes& sizes, uint32_t level) {
    if (!level || level >= sizes.size()) return {};
    Box stock{};
    for (int a = 0; a < 3; ++a) {
        const float side = sizes[level][a];
        if (!(side > 0) || !std::isfinite(side) || !std::isfinite(zone.lo[a]) || !std::isfinite(zone.hi[a]) ||
            !(zone.lo[a] < zone.hi[a])) return {};
        const double centre = (static_cast<double>(zone.lo[a]) + zone.hi[a]) / 2;
        stock.lo[a] = static_cast<float>(centre - side / 2);
        stock.hi[a] = static_cast<float>(centre + side / 2);
        if (!std::isfinite(stock.lo[a]) || !std::isfinite(stock.hi[a])) return {};
    }
    return stock;
}

enum class Status { Invalid, Unresolved, Unchanged, Compacted };
struct Result {
    Status status = Status::Invalid;
    Bytes bytes; // only a validated replacement is returned
    size_t before = 0, after = 0;
};

struct Chunk {
    View key;
    Brick first;
    std::array<View, 64> blocks;
    uint64_t present = 0;
    Brick brick(unsigned i) const {
        return {first[0] + int(i & 3), first[1] + int((i >> 2) & 3), first[2] + int(i >> 4)};
    }
};

inline bool read_chunk(View& input, Chunk& chunk) {
    if (input.size() < 8) return false;
    int16_t key[4];
    std::memcpy(key, input.data(), sizeof key);
    if (key[3] != 6) return false;
    for (int a = 0; a < 3; ++a) {
        if (key[a] % 32) return false;
        chunk.first[a] = key[a] / 8;
    }
    chunk.key = input.first(8);
    input = input.subspan(8);
    chunk.present = 0;
    for (unsigned i = 0; i < 64; ++i) {
        if (input.empty()) return false;
        const uint8_t tag = input[0];
        size_t n = 1;
        if (tag >= 0xc0) {
            if (input.size() < 2) return false;
            // v6 has 14 length bits, including the trailing check. The loader accepts at most 2048 bytes (§16).
            const size_t payload = (size_t(tag & 0x3f) << 8) | input[1];
            n = 2 + payload;
            if (payload <= 2 || payload > 2048 || n > input.size()) return false;
        } else if (tag > 0x80) return false; // no known uniform encoding above material 127
        chunk.blocks[i] = input.first(n);
        if (tag) chunk.present |= uint64_t{1} << i;
        input = input.subspan(n);
    }
    return true;
}

template<class Reader>
bool decode(View block, Cells& cells, Reader& reader) {
    if (block[0] >= 0xc0) {
        // The codec excludes the trailing little-endian check. The v6 loader checks it
        // against the decoded bytes before material remapping (docs/re/build.md §16).
        if (!reader.decode(block.subspan(2, block.size() - 4), cells)) return false;
        const auto check = block[block.size() - 2] | (block.back() << 8);
        return static_cast<uint16_t>(XXH3_64bits(cells.data(), sizeof cells)) == check;
    }
    if (!block[0]) return false;
    cells.fill(block[0] == 1 ? 0 : static_cast<uint16_t>(0xff00 | (block[0] - 1)));
    return true;
}

inline bool identical(View a, View b) {
    return a.size() == b.size() && std::equal(a.begin(), a.end(), b.begin());
}

inline uint64_t chunk_key_u64(View key) {
    uint64_t out = 0;
    std::memcpy(&out, key.data(), sizeof out);
    return out;
}

// Open-addressed set of non-zero 64-bit chunk keys (key[3] == 6 guarantees key != 0).
// Replaces per-node std::set allocations with a single pre-sized flat buffer.
class FlatKeySet {
    std::vector<uint64_t> slots_;
    size_t mask_ = 0;
    size_t count_ = 0;
public:
    explicit FlatKeySet(size_t expected_max = 0) {
        size_t cap = 16;
        const size_t want = expected_max <= 4096 ? expected_max * 2 : 8192;
        while (cap < want && cap < 8192) cap <<= 1;
        slots_.assign(cap, 0);
        mask_ = cap - 1;
    }
    bool insert(uint64_t key) {
        if (!key) return false;
        if (count_ * 2 >= slots_.size()) {
            std::vector<uint64_t> next(slots_.size() * 2, 0);
            const size_t next_mask = next.size() - 1;
            for (const uint64_t k : slots_) {
                if (!k) continue;
                size_t p = hash(k) & next_mask;
                while (next[p]) p = (p + 1) & next_mask;
                next[p] = k;
            }
            slots_.swap(next);
            mask_ = next_mask;
        }
        size_t p = hash(key) & mask_;
        for (;;) {
            if (!slots_[p]) {
                slots_[p] = key;
                ++count_;
                return true;
            }
            if (slots_[p] == key) return false;
            p = (p + 1) & mask_;
        }
    }
private:
    static size_t hash(uint64_t k) {
        return static_cast<size_t>(XXH3_64bits(&k, sizeof k));
    }
};

struct Digest128 {
    uint64_t lo = 0, hi = 0;
    bool operator==(const Digest128&) const = default;
};

struct Digest256 {
    Digest128 a, b;
    bool operator==(const Digest256&) const = default;
};

// kiln-game-value: not a game value: independent odd 64-bit seed for dual-XXH3 256-bit cache digest
inline constexpr uint64_t kDigestSeedB = 0x517cc1b727220a95ull;

inline Digest128 digest128(View data) {
    const XXH128_hash_t h = XXH3_128bits(data.data(), data.size());
    return {h.low64, h.high64};
}

inline Digest256 digest256(View data) {
    const XXH128_hash_t a = XXH3_128bits(data.data(), data.size());
    const XXH128_hash_t b = XXH3_128bits_withSeed(data.data(), data.size(), kDigestSeedB);
    return {{a.low64, a.high64}, {b.low64, b.high64}};
}

// Re-parse both complete records. 'cleared' is the independent evidence of which nonzero blocks
// compared equal to baked. A missing chunk is legal only when no block is left in that chunk.
// When 'chunk_validated' is non-null, chunks already validated with identical raw bytes and stock
// skip redundant decode() calls while still verifying chunk structure and kept block bytes verbatim.
template<class Reader>
bool validate_chunks(View original, View candidate, const Box& stock, const std::vector<uint64_t>& cleared,
                     const std::vector<uint8_t>* chunk_validated, Reader& reader) {
    if ((chunk_validated && chunk_validated->size() != cleared.size()) ||
        candidate.size() < header_size || candidate.size() > original.size() ||
        !identical(candidate.first(header_size), original.first(header_size))) return false;
    original = original.subspan(header_size);
    candidate = candidate.subspan(header_size);
    for (size_t idx = 0; idx < cleared.size(); ++idx) {
        const uint64_t mask = cleared[idx];
        const bool skip_decode = chunk_validated && (*chunk_validated)[idx] != 0;
        Chunk src, dst;
        if (!read_chunk(original, src) || (mask & ~src.present)) return false;
        const uint64_t kept = src.present & ~mask;
        if (kept && (!read_chunk(candidate, dst) || !identical(src.key, dst.key) || dst.present != kept)) return false;
        for (unsigned i = 0; i < 64; ++i) {
            const uint64_t bit = uint64_t{1} << i;
            if ((mask & bit) && stock.touches(src.brick(i))) return false;
            if (!(kept & bit)) continue;
            if (!identical(src.blocks[i], dst.blocks[i])) return false;
            if (skip_decode) continue;
            Cells before, after;
            if (!decode(src.blocks[i], before, reader) ||
                !decode(dst.blocks[i], after, reader) || before != after) return false;
        }
    }
    return original.empty() && candidate.empty();
}

template<class Reader>
bool validate(View original, View candidate, const Box& stock, const std::vector<uint64_t>& cleared, Reader& reader) {
    return validate_chunks(original, candidate, stock, cleared, nullptr, reader);
}

template<class Reader>
Result compact(View original, const Box& stock, Reader& reader) {
    if (original.size() < header_size || original[0] != 6) return {};
    Bytes out;
    out.reserve(original.size());
    out.insert(out.end(), original.begin(), original.begin() + header_size);
    View input = original.subspan(header_size);
    const size_t max_chunks = std::min<size_t>(4096, input.size() / 72);
    std::vector<uint64_t> cleared;
    cleared.reserve(max_chunks);
    FlatKeySet seen(max_chunks);
    size_t remaining = 0;
    bool changed = false;
    while (!input.empty()) {
        Chunk chunk;
        if (cleared.size() == 4096 || !read_chunk(input, chunk) || !seen.insert(chunk_key_u64(chunk.key))) return {};
        uint64_t mask = 0;
        for (unsigned i = 0; i < 64; ++i) {
            const uint64_t bit = uint64_t{1} << i;
            if (!(chunk.present & bit)) continue;
            const Brick brick = chunk.brick(i);
            if (stock.touches(brick)) continue;
            Cells saved, base;
            if (!decode(chunk.blocks[i], saved, reader)) return {};
            if (!reader.baked(brick, base)) return {Status::Unresolved, {}};
            if (saved == base) mask |= bit;
        }
        cleared.push_back(mask);
        if (mask || !chunk.present) changed = true;
        if (!(chunk.present & ~mask)) continue;
        ++remaining;
        out.insert(out.end(), chunk.key.begin(), chunk.key.end());
        for (unsigned i = 0; i < 64; ++i) {
            const View block = chunk.blocks[i];
            if (mask & (uint64_t{1} << i)) out.push_back(0);
            else out.insert(out.end(), block.begin(), block.end());
        }
    }
    if (!changed) return {Status::Unchanged, {}};
    if (!validate(original, out, stock, cleared, reader)) return {};
    return {Status::Compacted, std::move(out), cleared.size(), remaining};
}

// ---- Pure-byte, session-scoped compaction cache (Tier 1 exact record + Tier 2 per-chunk reuse) ----
// Retains no game pointers, loaded resources, or decoded terrain cells — only validated byte digests,
// compacted v6 bytes, and compact per-chunk cleared-mask summaries.
struct CacheScope {
    uint32_t session = 0;
    uintptr_t editor_tag = 0; // opaque identity tag alongside session; never dereferenced
    uint64_t columns_x = 0;
    uint64_t columns_z = 0;
    bool operator==(const CacheScope&) const = default;
};

struct BoxKey {
    std::array<uint32_t, 6> bits{}; // normalized IEEE-754 bits of lo[0..2], hi[0..2]; ignores padding lane [3]
    bool operator==(const BoxKey&) const = default;
};

inline bool box_finite(const Box& b) {
    for (int a = 0; a < 3; ++a)
        if (!std::isfinite(b.lo[a]) || !std::isfinite(b.hi[a])) return false;
    return true;
}

inline uint32_t float_key_bits(float v) {
    uint32_t bits = 0;
    std::memcpy(&bits, &v, sizeof bits);
    // kiln-game-value: not a game value: IEEE-754 float magnitude mask to fold -0.0f to +0.0f regardless of DAZ/FTZ
    if ((bits & 0x7fffffffu) == 0u) return 0u;
    return bits;
}

inline bool box_key_finite(const BoxKey& k) {
    // kiln-game-value: not a game value: IEEE-754 float exponent mask (all-ones = Inf or NaN)
    constexpr uint32_t kExpMask = 0x7f800000u;
    for (const uint32_t bits : k.bits)
        if ((bits & kExpMask) == kExpMask) return false;
    return true;
}

inline BoxKey make_box_key(const Box& b) {
    BoxKey k{};
    for (int a = 0; a < 3; ++a) {
        k.bits[a] = float_key_bits(b.lo[a]);
        k.bits[a + 3] = float_key_bits(b.hi[a]);
    }
    return k;
}

struct RegionKey {
    BoxKey box;
    BoxKey stock;
    Digest256 header_digest;
    bool operator==(const RegionKey&) const = default;
};

struct RegionKeyHash {
    size_t operator()(const RegionKey& k) const noexcept {
        std::array<uint32_t, 20> raw{};
        std::copy(k.box.bits.begin(), k.box.bits.end(), raw.begin());
        std::copy(k.stock.bits.begin(), k.stock.bits.end(), raw.begin() + 6);
        const uint64_t digests[4] = {
            k.header_digest.a.lo, k.header_digest.a.hi,
            k.header_digest.b.lo, k.header_digest.b.hi,
        };
        std::memcpy(raw.data() + 12, digests, sizeof digests);
        return static_cast<size_t>(XXH3_64bits(raw.data(), sizeof raw));
    }
};

struct ChunkSummary {
    uint64_t key = 0;      // raw 8-byte v6 chunk key
    uint64_t cleared = 0;  // previously computed cleared-block mask
    Digest128 digest{};    // XXH3-128 of raw chunk bytes (key + 64 blocks)
    uint32_t raw_size = 0; // exact raw byte length of the chunk in original
    uint8_t validated = 0; // 1 when full validate() verified all kept blocks (Compacted); 0 if only Unchanged
};

inline const ChunkSummary* find_chunk_summary(const std::vector<ChunkSummary>& sorted, uint64_t key) {
    const auto it = std::lower_bound(sorted.begin(), sorted.end(), key,
                                     [](const ChunkSummary& s, uint64_t k) { return s.key < k; });
    return it != sorted.end() && it->key == key ? &*it : nullptr;
}

// Precondition: when prior_chunks is non-null, it was produced for the same stock box, material header,
// and baked world (enforced by Cache via RegionKey + CacheScope).
template<class Reader>
Result compact_with_prior(View original, const Box& stock, Reader& reader,
                          const std::vector<ChunkSummary>* prior_chunks,
                          std::vector<ChunkSummary>& out_chunks,
                          size_t& out_reused_chunks,
                          size_t& out_rebuilt_chunks) {
    out_chunks.clear();
    out_reused_chunks = 0;
    out_rebuilt_chunks = 0;
    if (original.size() < header_size || original[0] != 6) return {};
    Bytes out;
    out.reserve(original.size());
    out.insert(out.end(), original.begin(), original.begin() + header_size);
    View input = original.subspan(header_size);
    const size_t max_chunks = std::min<size_t>(4096, input.size() / 72);
    std::vector<uint64_t> cleared;
    cleared.reserve(max_chunks);
    std::vector<uint8_t> chunk_validated;
    chunk_validated.reserve(max_chunks);
    std::vector<ChunkSummary> summaries;
    summaries.reserve(max_chunks);
    FlatKeySet seen(max_chunks);
    size_t remaining = 0;
    bool changed = false;
    size_t reused_count = 0;
    size_t rebuilt_count = 0;

    while (!input.empty()) {
        const uint8_t* const chunk_begin = input.data();
        Chunk chunk;
        if (cleared.size() == 4096 || !read_chunk(input, chunk)) return {};
        const uint64_t key_u64 = chunk_key_u64(chunk.key);
        if (!seen.insert(key_u64)) return {};
        const size_t raw_size = static_cast<size_t>(input.data() - chunk_begin);
        if (raw_size > UINT32_MAX) return {};
        const Digest128 chunk_digest = digest128(View(chunk_begin, raw_size));

        uint64_t mask = 0;
        bool reused = false;
        bool already_validated = false;
        if (prior_chunks && !prior_chunks->empty()) {
            if (const auto* prev = find_chunk_summary(*prior_chunks, key_u64)) {
                if (prev->raw_size == raw_size && prev->digest == chunk_digest &&
                    (prev->cleared & ~chunk.present) == 0) {
                    bool mask_ok = true;
                    uint64_t m = prev->cleared;
                    while (m) {
                        const unsigned i = static_cast<unsigned>(std::countr_zero(m));
                        m &= m - 1;
                        if (stock.touches(chunk.brick(i))) {
                            mask_ok = false;
                            break;
                        }
                    }
                    if (mask_ok) {
                        mask = prev->cleared;
                        reused = true;
                        already_validated = prev->validated != 0;
                    }
                }
            }
        }

        if (reused) {
            ++reused_count;
        } else {
            ++rebuilt_count;
            for (unsigned i = 0; i < 64; ++i) {
                const uint64_t bit = uint64_t{1} << i;
                if (!(chunk.present & bit)) continue;
                const Brick brick = chunk.brick(i);
                if (stock.touches(brick)) continue;
                Cells saved, base;
                if (!decode(chunk.blocks[i], saved, reader)) return {};
                if (!reader.baked(brick, base)) return {Status::Unresolved, {}};
                if (saved == base) mask |= bit;
            }
        }

        cleared.push_back(mask);
        chunk_validated.push_back(already_validated ? uint8_t{1} : uint8_t{0});
        summaries.push_back(ChunkSummary{
            key_u64, mask, chunk_digest, static_cast<uint32_t>(raw_size),
            already_validated ? uint8_t{1} : uint8_t{0},
        });
        if (mask || !chunk.present) changed = true;
        if (!(chunk.present & ~mask)) continue;
        ++remaining;
        out.insert(out.end(), chunk.key.begin(), chunk.key.end());
        for (unsigned i = 0; i < 64; ++i) {
            const View block = chunk.blocks[i];
            if (mask & (uint64_t{1} << i)) out.push_back(0);
            else out.insert(out.end(), block.begin(), block.end());
        }
    }

    if (!changed) {
        std::sort(summaries.begin(), summaries.end(),
                  [](const ChunkSummary& a, const ChunkSummary& b) { return a.key < b.key; });
        out_chunks = std::move(summaries);
        out_reused_chunks = reused_count;
        out_rebuilt_chunks = rebuilt_count;
        return {Status::Unchanged, {}};
    }
    if (!validate_chunks(original, out, stock, cleared, &chunk_validated, reader)) return {};
    for (auto& s : summaries) s.validated = 1;
    std::sort(summaries.begin(), summaries.end(),
              [](const ChunkSummary& a, const ChunkSummary& b) { return a.key < b.key; });
    out_chunks = std::move(summaries);
    out_reused_chunks = reused_count;
    out_rebuilt_chunks = rebuilt_count;
    return {Status::Compacted, std::move(out), cleared.size(), remaining};
}

enum class CacheHit { Cold, Tier1Exact, Tier2Chunk };

struct CachedResult {
    Result result;
    CacheHit hit = CacheHit::Cold;
    size_t reused_chunks = 0;
    size_t rebuilt_chunks = 0;
};

class Cache {
public:
    static constexpr size_t kDefaultMaxEntries = 64;
    static constexpr size_t kDefaultMaxBytes = 64u * 1024u * 1024u;

    struct Lookup {
        CacheHit kind = CacheHit::Cold;
        Result exact_result;
        std::vector<ChunkSummary> prior_chunks;
        RegionKey region{};
        Digest256 record_digest{};
        size_t original_size = 0;
        uint64_t generation = 0;
        bool cacheable = false;
    };

    explicit Cache(size_t max_entries = kDefaultMaxEntries, size_t max_bytes = kDefaultMaxBytes)
        : max_entries_(max_entries), max_bytes_(max_bytes) {}

    void clear() {
        lru_.clear();
        index_.clear();
        total_bytes_ = 0;
        has_scope_ = false;
        scope_ = {};
        ++generation_;
    }

    void sync_scope(const CacheScope& scope) {
        if (!has_scope_ || !(scope_ == scope)) {
            clear();
            scope_ = scope;
            has_scope_ = true;
        }
    }

    Lookup lookup(const CacheScope& scope, const Box& box, const Box& stock, View original) {
        sync_scope(scope);
        Lookup out{};
        out.generation = generation_;
        if (original.size() < header_size || original[0] != 6 || !box_finite(box) || !box_finite(stock)) return out;
        out.region = {make_box_key(box), make_box_key(stock), digest256(original.first(header_size))};
        out.record_digest = digest256(original);
        out.original_size = original.size();
        out.cacheable = true;

        const auto it = index_.find(out.region);
        if (it == index_.end()) return out;

        const auto entry_it = it->second;
        if (entry_it->original_size == out.original_size && entry_it->record_digest == out.record_digest) {
            lru_.splice(lru_.begin(), lru_, entry_it);
            out.kind = CacheHit::Tier1Exact;
            out.exact_result = {entry_it->status, entry_it->bytes, entry_it->before, entry_it->after};
            return out;
        }

        out.kind = CacheHit::Tier2Chunk;
        out.prior_chunks = entry_it->chunks;
        return out;
    }

    bool commit(const CacheScope& scope, uint64_t expected_generation, const RegionKey& region,
                size_t original_size, const Digest256& record_digest, const Result& result,
                std::vector<ChunkSummary>&& chunks) {
        if (!has_scope_ || !(scope_ == scope) || generation_ != expected_generation) return false;
        if (original_size < header_size || !box_key_finite(region.box) || !box_key_finite(region.stock)) return false;
        if (result.status != Status::Compacted && result.status != Status::Unchanged) return false;

        Bytes payload = result.status == Status::Compacted
                            ? Bytes(result.bytes.begin(), result.bytes.end())
                            : Bytes{};
        std::vector<ChunkSummary> compact_chunks =
            chunks.capacity() > chunks.size()
                ? std::vector<ChunkSummary>(chunks.begin(), chunks.end())
                : std::move(chunks);
        const size_t entry_bytes = payload.size() + compact_chunks.size() * sizeof(ChunkSummary);

        if (max_entries_ == 0 || entry_bytes > max_bytes_) return false;

        erase_key(region);
        while (!lru_.empty() && (lru_.size() >= max_entries_ || total_bytes_ > max_bytes_ - entry_bytes)) {
            const auto& victim = lru_.back();
            total_bytes_ -= victim.accounted_bytes;
            index_.erase(victim.region);
            lru_.pop_back();
        }

        lru_.push_front(Entry{
            region,
            original_size,
            record_digest,
            result.status,
            std::move(payload),
            result.before,
            result.after,
            std::move(compact_chunks),
            entry_bytes,
        });
        try {
            index_.emplace(region, lru_.begin());
        } catch (...) {
            lru_.pop_front();
            throw;
        }
        total_bytes_ += entry_bytes;
        return true;
    }

    template<class Reader>
    CachedResult compact(const CacheScope& scope, const Box& box, const Box& stock, View original, Reader& reader) {
        sync_scope(scope);
        if (original.size() < header_size || original[0] != 6) return {};
        auto lk = lookup(scope, box, stock, original);
        if (lk.kind == CacheHit::Tier1Exact) return {std::move(lk.exact_result), CacheHit::Tier1Exact, 0, 0};

        std::vector<ChunkSummary> summaries;
        size_t reused = 0, rebuilt = 0;
        auto res = compact_with_prior(original, stock, reader,
                                      lk.kind == CacheHit::Tier2Chunk ? &lk.prior_chunks : nullptr,
                                      summaries, reused, rebuilt);
        if (lk.cacheable && (res.status == Status::Compacted || res.status == Status::Unchanged)) {
            commit(scope, lk.generation, lk.region, lk.original_size, lk.record_digest, res, std::move(summaries));
        }
        return {std::move(res), lk.kind, reused, rebuilt};
    }

    size_t entry_count() const { return lru_.size(); }
    size_t total_bytes() const { return total_bytes_; }
    size_t max_entries() const { return max_entries_; }
    size_t max_bytes() const { return max_bytes_; }
    uint64_t generation() const { return generation_; }

private:
    struct Entry {
        RegionKey region{};
        size_t original_size = 0;
        Digest256 record_digest{};
        Status status = Status::Invalid;
        Bytes bytes;
        size_t before = 0;
        size_t after = 0;
        std::vector<ChunkSummary> chunks;
        size_t accounted_bytes = 0;
    };

    void erase_key(const RegionKey& region) {
        const auto it = index_.find(region);
        if (it == index_.end()) return;
        total_bytes_ -= it->second->accounted_bytes;
        lru_.erase(it->second);
        index_.erase(it);
    }

    size_t max_entries_ = kDefaultMaxEntries;
    size_t max_bytes_ = kDefaultMaxBytes;
    bool has_scope_ = false;
    CacheScope scope_{};
    uint64_t generation_ = 0;
    size_t total_bytes_ = 0;
    std::list<Entry> lru_;
    std::unordered_map<RegionKey, std::list<Entry>::iterator, RegionKeyHash> index_;
};
} // namespace kb::voxel_save
