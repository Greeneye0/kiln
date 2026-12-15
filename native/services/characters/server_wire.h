// SPDX-License-Identifier: MIT
// gate: binder playerState (Save2 character replication, qualified by characters.server)
// Game layout and byte order: docs/re/characters.md, "Server-held characters". No game pointers escape a call.
#pragma once
#include "kiln_characters.h"

#include <algorithm>
#include <array>
#include <atomic>
#include <bit>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <span>
#include <string_view>
#include <vector>

namespace server_characters {
using Bytes = std::vector<uint8_t>;
using View = std::span<const uint8_t>;
using Decoder = size_t (*)(void*, size_t, const void*, size_t);
constexpr size_t Header = 14; // S2BH, header revision, kind, compression, character revision
constexpr size_t MaxEntity = 1024 * 1024; // independent allocation ceiling, including decompression
constexpr size_t MaxEntries = 11000; // kiln-game-value: kept: bounded by characters/ParseUpload, docs/re/characters.md section 4, tested across server builds
constexpr size_t MaxBody = 14 + MaxEntity + 8 * MaxEntries;
static_assert(std::endian::native == std::endian::little);
static_assert(sizeof(KilnCharacterExchange) == 96 && offsetof(KilnCharacterExchange, operation) == 80);

// The spans have element counts, NOT byte lengths. The fields omitted here belong to the game.
// Derived from the upload reader and both branches of the reply writer. Exact executable qualification
// plus a second check of the captured offsets are mandatory before any code uses this projection.
struct Buffer {
    const uint8_t* data;
    size_t count;
    size_t capacity;
};
struct Replication {
    uint64_t reserved;
    uint32_t handle;
    uint8_t state, pad1[3];
    uint32_t generation;
    uint8_t final_save, pad2[3];
    Buffer entity;
    uint8_t pad3[16];
    uint8_t mode;
    uint8_t delta[95];
    Buffer ids;
    uint8_t pad4[16];
    Buffer values;
    uint8_t pad5[24];
    uint8_t full, final_sent, pad6[10];
    uint32_t version;
    uint8_t cursor[8];
    Buffer wire;
};
// kiln-game-value: kept: Save2 spans reviewed by the server character lane on all six qualified server SHAs, anchored by labbot/save.upload and tested by server_characters_sigdb_test.py
static_assert(offsetof(Replication, entity) == 24 && offsetof(Replication, mode) == 64 &&
              offsetof(Replication, ids) == 160 && offsetof(Replication, values) == 200 &&
              offsetof(Replication, full) == 248 && offsetof(Replication, version) == 260 &&
              offsetof(Replication, wire) == 272);

struct Result {
    uint8_t error, pad[3];
    uint32_t detail;
    uint8_t entity_flag;
    void refuse() { error = 9; detail = 0; entity_flag = 0; } // the parser's malformed-data result
};

// The upload always contains isNewCharacter. The inversion that yields R.has_entity
// moved from the caller into ParseUpload on 27235125 and stayed there on 27410843. Preserve the raw result for the caller.
enum class UploadResult { Unknown, IsNew, HasEntity };

constexpr UploadResult upload_result(std::string_view sha) {
    // kiln-game-value: sigdb characters.server.qualification.builds, ParseUpload returns hasEntity on these verified images
    // (27235125, 27410843; server_characters_sigdb_test.py checks the parser and its caller in each).
    if (sha == "41bef0566eefafc2c40e44d40d3c95249c718958f11a4677980a063e9fa35ea3" ||
        sha == "8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427")
        return UploadResult::HasEntity;
    // kiln-game-value: sigdb characters.server.qualification.builds, Reassemble inverts isNew on these verified images.
    if (sha == "c5c9fe50c6398d2adedd98923c2d04bf9d9b4af64c1447ac167cdf8f874ff84f" ||
        sha == "f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2" ||
        sha == "d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605" ||
        sha == "3eda8e4e573afc5cea38620d1cc00edfc9944ccab1dc2a9fe8360dfe7c3ed956")
        return UploadResult::IsNew;
    return UploadResult::Unknown;
}

constexpr bool saved_entity(const Result& r, UploadResult format) {
    return !r.error && ((format == UploadResult::IsNew && r.entity_flag == 0) ||
                        (format == UploadResult::HasEntity && r.entity_flag == 1));
}

inline uint32_t word(const uint8_t* src) {
    uint32_t x;
    std::memcpy(&x, src, sizeof x);
    return x;
}

inline void append(Bytes& data, uint32_t x) {
    const auto start = data.size();
    data.resize(start + sizeof x);
    std::memcpy(data.data() + start, &x, sizeof x);
}

inline bool valid(const Buffer& b, size_t limit) {
    return b.count <= limit && b.count <= b.capacity && (b.count == 0 || b.data != nullptr);
}

inline bool header(View entity) {
    return entity.size() > Header && entity.size() <= MaxEntity && !std::memcmp(entity.data(), "S2BH", 4) &&
           word(entity.data() + 4) == 2 && entity[8] == 9 && entity[9] <= 1 &&
           (word(entity.data() + 10) == 5 || word(entity.data() + 10) == 6);
}

// The client's original stays compressed if it arrived that way. Managed code only sees a separate
// normalized copy and can never change the echo by modifying the buffer given to the profile codec.
struct Snapshot {
    Bytes entity, ids, values;

    bool copy(const Replication& r) {
        if (!valid(r.entity, MaxEntity) || !valid(r.ids, MaxEntries) || !valid(r.values, MaxEntries) ||
            r.ids.count != r.values.count || !header({r.entity.data, r.entity.count})) return false;
        entity.assign(r.entity.data, r.entity.data + r.entity.count);
        ids.resize(r.ids.count * sizeof(uint32_t));
        values.resize(ids.size());
        if (!ids.empty()) {
            std::memcpy(ids.data(), r.ids.data, ids.size());
            std::memcpy(values.data(), r.values.data, values.size());
        }
        return true;
    }

    Bytes upload(Decoder decode) const {
        if (!header(entity)) return {};
        Bytes body(6, 0);
        if (entity[9]) {
            if (!decode) return {};
            body.insert(body.end(), entity.begin(), entity.begin() + Header);
            body[6 + 9] = 0;
            body.resize(6 + MaxEntity);
            size_t n = decode(body.data() + 6 + Header, MaxEntity - Header, entity.data() + Header, entity.size() - Header);
            if (!n || n > MaxEntity - Header) return {};
            body.resize(6 + Header + n);
        } else {
            body.insert(body.end(), entity.begin(), entity.end());
        }
        const auto length = static_cast<uint32_t>(body.size() - 6);
        std::memcpy(body.data() + 2, &length, sizeof length);
        append(body, static_cast<uint32_t>(4 + ids.size() + values.size()));
        append(body, static_cast<uint32_t>(ids.size() / sizeof(uint32_t)));
        body.insert(body.end(), ids.begin(), ids.end());
        body.insert(body.end(), values.begin(), values.end());
        return body;
    }

    // Outer compression byte, version, final, entity length, mode and entry count.
    size_t reply_size() const { return 15 + entity.size() + ids.size() + values.size(); }

    // Only these four inputs are read by WriteReply. Never copy a real server payload or a dirty delta
    // into the private view. The worker still owns version, compression, checksum and chunking.
    Replication reply(uint8_t final_save) const {
        Replication out{};
        out.final_save = final_save;
        out.entity = {entity.data(), entity.size(), entity.size()};
        out.mode = 2; // complete map, including an explicitly empty map
        const size_t n = ids.size() / sizeof(uint32_t);
        out.ids = {ids.data(), n, n};
        out.values = {values.data(), n, n};
        return out;
    }
};

inline bool canonical(View body) {
    if (body.size() < 14 || body.size() > MaxBody || body[0] || body[1]) return false;
    const size_t length = word(body.data() + 2);
    if (length > body.size() - 14 || !header(body.subspan(6, length)) || body[6 + 9]) return false;
    const size_t n = word(body.data() + 10 + length);
    return n <= MaxEntries && word(body.data() + 6 + length) == 4 + n * 8 && body.size() == 14 + length + n * 8;
}

struct Session {
    uintptr_t slot = 0; // identity token only, never dereferenced
    uint32_t handle = 0;
    uint64_t account = 0;
    std::array<uint8_t, 16> id{};
    Snapshot original;
    bool override_spawn = false;
    uint32_t scene = 0;
    std::atomic<uint32_t> echoed{0};
    bool knowledge_pending = true; // only consumed by the server tick's player knowledge planner

    bool owns(const Replication& r) const {
        return handle && handle == r.handle && slot == reinterpret_cast<uintptr_t>(&r);
    }
    bool may_send(const Replication& r) const {
        return owns(r) && r.version && echoed.load(std::memory_order_acquire) == r.version;
    }
    KilnCharacterExchange exchange(const Bytes& body, uint32_t operation) const {
        KilnCharacterExchange e{};
        e.size = sizeof e;
        e.handle = handle;
        e.account = account;
        std::copy(id.begin(), id.end(), e.id);
        e.body = body.data();
        e.length = body.size();
        e.operation = operation;
        return e;
    }
};

inline const char* refusal(const KilnBuildInfo& b, bool identities, bool feature, bool qualified) {
    if (b.side != KILN_SIDE_SERVER) return "Server characters require a dedicated server.";
    if (!b.verified) return "Server characters refuse an unverified game build.";
    if (!b.hooks_enabled) return "Server characters require game hooks.";
    if (!identities) return "Player identity tracking is unavailable or simulated.";
    if (!feature) return "The characters.server switch is off or a required save, knowledge or spawn symbol is missing.";
    if (!qualified) return "The character transport is not qualified on this server build.";
    return nullptr;
}
} // namespace server_characters
