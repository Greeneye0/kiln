// SPDX-License-Identifier: MIT
// KFC4 metadata only, never resource/content payloads. Layout: tools/kfc/kfc/archive.py.
#pragma once
#include <algorithm>
#include <filesystem>
#include <fstream>
#include <unordered_map>
#include <unordered_set>

#include "assets.h"

namespace ka {
constexpr uint32_t kVfxType = 0xe64ee036u;
constexpr uint32_t kVfxMetadataMaxKeys = 1u << 20;
constexpr uint32_t kVfxMaxListedKeys = 65536;
using VfxKeys = std::unordered_set<Key, KeyHash>;

inline bool read_vfx_census(const std::filesystem::path& path, VfxKeys* out, std::string* why) {
    out->clear();
    auto bad = [&] { *why = "original VFX KFC metadata missing, truncated or unsupported"; return false; };
    std::ifstream f(path, std::ios::binary | std::ios::ate);
    if (!f) return bad();
    const auto end = f.tellg();
    if (end < 0x90) return bad();
    const uint64_t bytes = static_cast<uint64_t>(end);
    uint8_t h[0x90];
    f.seekg(0);
    if (!f.read(reinterpret_cast<char*>(h), sizeof h) || std::memcmp(h, "KFC4", 4)) return bad();
    const auto word = [](const uint8_t* p) { uint32_t n; std::memcpy(&n, p, 4); return n; };
    const uint64_t tables = word(h + 4);
    if (tables < sizeof h || tables > bytes) return bad();
    struct Loc { uint64_t off; uint32_t count; };
    const auto loc = [&](size_t at) { return Loc{at + uint64_t(word(h + at)), word(h + at + 4)}; };
    const Loc order = loc(0x38), keys = loc(0x60), types = loc(0x78), bundles = loc(0x80);
    const auto fits = [&](Loc l, uint32_t stride, uint32_t max) {
        return l.count <= max && (!l.count || l.off >= sizeof h) && l.off <= tables && l.count <= (tables - l.off) / stride;
    };
    if (!fits(order, 4, kVfxMetadataMaxKeys) || !fits(keys, 32, kVfxMetadataMaxKeys) ||
        !fits(types, 4, 16384) || !fits(bundles, 12, 16384) || types.count != bundles.count) return bad();
    const auto read = [&](uint64_t at, void* dst, size_t n) {
        f.seekg(static_cast<std::streamoff>(at));
        return bool(f.read(static_cast<char*>(dst), static_cast<std::streamsize>(n)));
    };
    // Only the small type table is read whole; follow just this type's ordered key references.
    std::vector<uint32_t> ts(types.count);
    if (!read(types.off, ts.data(), ts.size() * 4)) return bad();
    bool found = false;
    VfxKeys stock;
    for (uint32_t i = 0; i < types.count; ++i) {
        if (ts[i] != kVfxType) continue;
        if (found) return bad();
        found = true;
        uint32_t b[3];
        if (!read(bundles.off + i * 12ull, b, sizeof b) || b[1] > order.count ||
            b[2] > order.count - b[1] || b[2] > kVfxMaxListedKeys) return bad();
        std::vector<uint32_t> ids(b[2]);
        if (!read(order.off + b[1] * 4ull, ids.data(), ids.size() * 4)) return bad();
        for (uint32_t id : ids) {
            uint8_t raw[32];
            if (id >= keys.count || !read(keys.off + id * 32ull, raw, sizeof raw)) return bad();
            Key k;
            std::memcpy(&k, raw, sizeof k);
            if (k.type != kVfxType) return bad();
            stock.insert(k);  // repeated aliases in the bundle consume one slot
        }
    }
    *out = std::move(stock);  // a valid archive with no VFX bundle has zero stock VFX keys
    return true;
}

// The admission limit of a start: the count limit in the game's code (0: this build does not say). A dedicated server has no
// VFX system and no such code; it takes what a client's larger table can hold, or it would refuse content its clients have.
inline uint32_t vfx_start_capacity(bool client, int64_t in_code) {
    if (in_code > 0 && in_code <= (1 << 20)) return static_cast<uint32_t>(in_code);
    return client ? 2048 : 4096;
}

// The caller safely copies the original list first. Preserve all distinct original/other-loader keys. The additions go in
// by whole groups: one that does not fit the room left is left out and the next one is tried. False if any was.
// No store lock/ReadGuard inversion.
inline bool vfx_merge_groups(const std::vector<Key>& original, const std::vector<std::vector<Key>>& groups, uint32_t capacity,
                             std::vector<Key>* out) {
    VfxKeys seen;
    out->clear();
    for (const Key& k : original)
        if (seen.insert(k).second) out->push_back(k);
    bool all = true;
    std::vector<Key> add;
    for (const std::vector<Key>& group : groups) {
        add.clear();
        VfxKeys own;
        for (const Key& k : group)
            if (!seen.count(k) && own.insert(k).second) add.push_back(k);
        if (add.empty()) continue;
        if (out->size() + add.size() > capacity) {
            all = false;
            continue;
        }
        seen.insert(add.begin(), add.end());
        out->insert(out->end(), add.begin(), add.end());
    }
    return all;
}
inline bool vfx_merge(const std::vector<Key>& original, const std::vector<Key>& added, uint32_t capacity,
                      std::vector<Key>* out) {
    return vfx_merge_groups(original, {added}, capacity, out);
}

// Capture identities while the snapshot is guarded; resolve mod provenance only after leaving the reader
// and merged mutex. Keys retained by the original/foreign enumeration were not omitted.
inline void vfx_omitted(const ResView& view, const std::vector<Key>& added, const std::vector<Key>& kept,
                        std::vector<ResourceRegistration>* out) {
    const VfxKeys present(kept.begin(), kept.end());
    out->clear();
    for (const Key& k : added)
        if (!present.count(k))
            if (const Served* sv = view.key(k); sv && sv->is_new) out->push_back({k, sv->registration});
}

// The additions by mod: the mods whose boot content is required first, then in the order of their first put (the order of
// `added`).
inline std::vector<std::vector<Key>> vfx_by_mod(const ResView& view, const std::vector<Key>& added) {
    struct Group {
        std::vector<Key> keys;
        bool required = false;
    };
    std::vector<Group> groups;
    std::unordered_map<std::string, size_t> at;
    for (const Key& k : added) {
        const Served* sv = view.key(k);
        if (!sv) continue;
        const VfxMod m = vfx_mod_of(*sv);
        const auto [g, fresh] = at.try_emplace(m.group, groups.size());
        if (fresh) groups.push_back({{}, m.required});
        groups[g->second].keys.push_back(k);
    }
    std::stable_partition(groups.begin(), groups.end(), [](const Group& g) { return g.required; });
    std::vector<std::vector<Key>> out;
    out.reserve(groups.size());
    for (Group& g : groups) out.push_back(std::move(g.keys));
    return out;
}

// What the table's limit left out of one merged list.
struct VfxTrim {
    std::vector<std::vector<ResourceRegistration>> mods;  // per left-out mod
    uint32_t room = 0, left = 0;
};
// The game's list: the originals, then every mod's effects that fit, whole mods only.
inline void vfx_list(const ResView& view, const std::vector<Key>& original, const std::vector<Key>& added, uint32_t capacity,
                     std::vector<Key>* out, VfxTrim* trim) {
    *trim = {};
    const std::vector<std::vector<Key>> groups = vfx_by_mod(view, added);
    if (vfx_merge_groups(original, groups, capacity, out)) return;
    const VfxKeys originals(original.begin(), original.end());
    trim->room = capacity > originals.size() ? capacity - static_cast<uint32_t>(originals.size()) : 0;
    trim->left = capacity > out->size() ? capacity - static_cast<uint32_t>(out->size()) : 0;
    std::vector<ResourceRegistration> omitted;
    for (const std::vector<Key>& group : groups) {
        vfx_omitted(view, group, *out, &omitted);
        if (!omitted.empty()) trim->mods.push_back(omitted);
    }
}
}  // namespace ka
