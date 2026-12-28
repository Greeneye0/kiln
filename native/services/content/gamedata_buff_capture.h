// SPDX-License-Identifier: MIT
// gate: binder definitions (portable host-tested model of explicitly-saved buff clone capture: explicit-save decision rule, filtered BuffTypeCollectionResource header builder, R8 swap at CapturesDone -> Capture)
// kiln.content gamedata: explicitly-saved buff clone capture (0.2.0-dev.33.39).
//
// CaptureOne reads only the map and each matched record's isSaved byte. Publish the IDs and flags together,
// separately from the writable registry mirror. No pointer into a later world can change a capture in progress.
// Each saving thread holds one reference through Capture, including its observers. No per-capture allocation.
#pragma once

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <limits>
#include <memory>
#include <string>
#include <string_view>
#include <vector>

#include "content.h"
#include "nlohmann/json.hpp"
#include "services/kiln_hooks.h"

namespace kc::gd::buff_capture {

inline constexpr uint64_t kCaptureHeaderMaxBytes = 64ull << 20;
inline constexpr uint32_t kCaptureCallCleanRoom = 18u;  // 18 non-RIP-relative bytes before `call characters/Capture`

// Exact layout offsets of keen::BuffTypeCollectionResource (32 bytes on verified builds).
struct CaptureHeaderLayout {
    uint32_t header_size = 0;
    uint32_t f_entries = 0;
    uint32_t f_keys = 0;
    uint32_t f_values = 0;
    uint32_t f_buffs = 0;
    uint32_t buckets0 = 0;
    uint32_t stride = 0, id_off = 0, saved_off = 0;
};

// Verified sigdb layout for saves/CapturesDone -> characters/Capture (gamedata.buff_clone_save_layout).
struct CaptureLayout {
    int64_t res_off = -1;
    int64_t mgr_off = -1;
    int64_t home_r8 = -1;
    uintptr_t call_site = 0;
    uintptr_t capture_fn = 0;

    bool valid() const noexcept {
        // kiln-game-value: sigdb @gamedata/BuffCaptureCall.unlock & @gamedata/BuffCaptureFn.spill
        return res_off == 0x67 && mgr_off == 0x6F && home_r8 == 0x18 && call_site != 0 && capture_fn != 0;
    }
};

// Case-insensitive ASCII comparison against "isSaved" (matching TType::field lookup).
inline bool is_saved_field_key(std::string_view key) noexcept {
    static constexpr std::string_view kTarget = "issaved";
    if (key.size() != kTarget.size()) return false;
    for (size_t i = 0; i < kTarget.size(); ++i) {
        unsigned char c = static_cast<unsigned char>(key[i]);
        if (c >= 'A' && c <= 'Z') c = static_cast<unsigned char>(c - 'A' + 'a');
        if (c != static_cast<unsigned char>(kTarget[i])) return false;
    }
    return true;
}

// True when a JSON value for `isSaved` explicitly sets it to true (matching parse_leaf for K_BOOL:
// boolean true, non-zero finite number, or {"set": <same>}; false for false/0/{"reset":true}/{"mul":1}/invalid).
inline bool json_sets_bool_true(const nlohmann::json& v, int depth = 0) noexcept {
    if (depth > 4) return false;
    if (v.is_boolean()) return v.get<bool>();
    if (v.is_number_unsigned()) return v.get<uint64_t>() != 0;
    if (v.is_number_integer()) return v.get<int64_t>() != 0;
    if (v.is_number_float()) {
        const double d = v.get<double>();
        return std::isfinite(d) && d != 0.0;
    }
    if (v.is_object()) {
        // Older world records can carry an unvalidated edit. Never throw from this noexcept reader.
        if (const auto reset = v.find("reset"); reset != v.end() && (!reset->is_boolean() || reset->get<bool>())) return false;
        const auto it = v.find("set");
        if (it != v.end()) return json_sets_bool_true(*it, depth + 1);
    }
    return false;
}

// True when a clone's own Def.fields explicitly writes `isSaved` to true (does not walk ancestor clone chains,
// so a clone of an explicitly-saved clone does not inherit explicit-save status unless its own fields state it).
inline bool def_fields_sets_is_saved_true(const nlohmann::json& fields) noexcept {
    if (!fields.is_object()) return false;
    for (auto it = fields.begin(); it != fields.end(); ++it) {
        if (is_saved_field_key(it.key()) && json_sets_bool_true(it.value())) return true;
    }
    return false;
}

// True when the store slot for a clone's `isSaved` byte carries at least one active layer from an owner other than
// `defs_owner` (e.g. a registry add/edit via registry_owner(), a data-pack rule, or a code write), ignoring registry
// layers skipped on a foreign-owned slot. Layers owned by `defs_owner` are ignored because `apply_fields` writes
// ancestor clones' fields under `defs_owner`.
inline bool slot_has_explicit_saved_layer(const Slot& slot, KilnOwner defs_owner) noexcept {
    for (const Layer& l : slot.layers) {
        if (l.owner == defs_owner) continue;
        if (slot.foreign && is_registry_layer_seq(l.seq)) continue;
        return true;
    }
    return false;
}

// Single source of truth for whether a buff clone will be captured into a character save.
// Missing placeholders and orphaned pack clones never save. An inherited `isSaved: true` (from a game buff base or an
// ancestor clone) stays unsaved unless the clone's own Def.fields or an active non-defs_owner layer sets it.
inline bool clone_will_save(bool placeholder, bool orphan, bool own_fields_sets_saved_true,
                            bool has_non_defs_layer, bool current_saved_byte) noexcept {
    return !placeholder && !orphan && (own_fields_sets_saved_true || has_non_defs_layer) && current_saved_byte;
}

// Game buffs follow their live `isSaved` byte directly (edits in both directions count).
inline bool game_buff_will_save(bool current_saved_byte) noexcept { return current_saved_byte; }

// Builds a filtered BuffTypeCollectionResource header into memory allocated by `alloc(size)`:
//   - `buffs` has the original record indices and stride. Only IDs and save flags are used by this call.
//   - `buffMap` (`entries`/`keys`/`values`) indexes all [0..game_count-1] game buffs plus the sorted distinct
//     clone slot indices in `saveable_clone_slots` (each in [game_count, total_records)).
// Every bucket range and every values[k] < total_records is validated before returning true.
template <class AllocFn>
inline bool build_filtered_header(const CaptureHeaderLayout& lay, const std::vector<uint8_t>& game_saved,
                                  uint32_t total_records, const std::vector<uint32_t>& ids,
                                  const std::vector<uint32_t>& saveable_clone_slots, AllocFn&& alloc,
                                  uintptr_t* out_header, uint64_t* out_bytes, std::string* err) {
    if (out_header) *out_header = 0;
    if (out_bytes) *out_bytes = 0;
    auto fail = [&](const std::string& why) {
        if (err) *err = why;
        return false;
    };
    const uint64_t fields_end = std::max({lay.f_entries, lay.f_keys, lay.f_values, lay.f_buffs}) + 8ull;
    const auto game_count = static_cast<uint32_t>(game_saved.size());
    if (!game_count || total_records < game_saved.size() || ids.size() != total_records ||
        lay.id_off + 4ull > lay.stride || lay.saved_off >= lay.stride ||
        !lay.buckets0 || (lay.buckets0 & (lay.buckets0 - 1u)) != 0 || lay.buckets0 > (1u << 20) ||
        fields_end > lay.header_size) {
        return fail("capture header layout or record counts are invalid");
    }

    std::vector<uint32_t> indexed;
    indexed.reserve(size_t{game_count} + saveable_clone_slots.size());
    for (uint32_t i = 0; i < game_count; ++i) indexed.push_back(i);
    uint32_t prev = UINT32_MAX;
    std::vector<uint32_t> sorted_clones = saveable_clone_slots;
    std::sort(sorted_clones.begin(), sorted_clones.end());
    for (uint32_t slot : sorted_clones) {
        if (slot < game_count || slot >= total_records) {
            return fail("capture header clone slot " + std::to_string(slot) + " is outside [" +
                        std::to_string(game_count) + ", " + std::to_string(total_records) + ")");
        }
        if (slot == prev) continue;
        prev = slot;
        indexed.push_back(slot);
    }

    const uint32_t K = static_cast<uint32_t>(indexed.size());
    uint64_t b64 = lay.buckets0;
    while (K > b64 / 4 * 3 && b64 < (1ull << 20)) b64 <<= 1;
    const uint32_t B = static_cast<uint32_t>(b64);
    const uint64_t head = (uint64_t{lay.header_size} + 15ull) & ~15ull;
    const uint64_t entries_sz = uint64_t{B} * 8ull;
    const uint64_t keys_sz = uint64_t{K} * 4ull;
    const uint64_t records_off = head + entries_sz + 2ull * keys_sz;
    if (uint64_t{total_records} * lay.stride > kCaptureHeaderMaxBytes) return fail("capture records exceed limit");
    const uint64_t total_sz = records_off + uint64_t{total_records} * lay.stride;
    if (total_sz > kCaptureHeaderMaxBytes) {
        return fail("capture header size " + std::to_string(total_sz) + " exceeds limit");
    }

    auto* blk = static_cast<uint8_t*>(alloc(static_cast<size_t>(total_sz)));
    if (!blk) {
        return fail("no memory for filtered buff capture header (" + std::to_string(total_sz) + " bytes)");
    }
    if (out_bytes) *out_bytes = total_sz;
    std::memset(blk, 0, static_cast<size_t>(total_sz));

    uint8_t* records = blk + records_off;
    for (uint32_t slot : indexed) {
        auto* rec = records + size_t{slot} * lay.stride;
        std::memcpy(rec + lay.id_off, &ids[slot], sizeof(uint32_t));
        rec[lay.saved_off] = slot < game_count ? game_saved[slot] : 1;
    }
    uint8_t* entries = blk + head;
    auto* keys = reinterpret_cast<uint32_t*>(blk + head + entries_sz);
    auto* values = reinterpret_cast<uint32_t*>(blk + head + entries_sz + keys_sz);

    std::stable_sort(indexed.begin(), indexed.end(),
                     [&](uint32_t a, uint32_t b) { return (ids[a] & (B - 1u)) < (ids[b] & (B - 1u)); });

    std::vector<uint32_t> start(B, 0), count(B, 0);
    for (uint32_t k = 0; k < K; ++k) {
        const uint32_t slot = indexed[k];
        const uint32_t bucket = ids[slot] & (B - 1u);
        if (!count[bucket]) start[bucket] = k;
        ++count[bucket];
        keys[k] = ids[slot];
        values[k] = slot;
    }
    for (uint32_t bucket = 0; bucket < B; ++bucket) {
        const uint32_t s = count[bucket] ? start[bucket] : (bucket ? start[bucket - 1u] + count[bucket - 1u] : 0u);
        start[bucket] = s;
        std::memcpy(entries + size_t{bucket} * 8u, &s, 4);
        std::memcpy(entries + size_t{bucket} * 8u + 4u, &count[bucket], 4);
    }

    auto write_blob = [&](uint32_t field_off, uintptr_t data, uint32_t n) -> bool {
        const int64_t rel = static_cast<int64_t>(data) - static_cast<int64_t>(reinterpret_cast<uintptr_t>(blk) + field_off);
        if (rel < std::numeric_limits<int32_t>::min() || rel > std::numeric_limits<int32_t>::max()) return false;
        const int32_t r32 = static_cast<int32_t>(rel);
        std::memcpy(blk + field_off, &r32, 4);
        std::memcpy(blk + field_off + 4u, &n, 4);
        return true;
    };
    if (!write_blob(lay.f_entries, reinterpret_cast<uintptr_t>(entries), B) ||
        !write_blob(lay.f_keys, reinterpret_cast<uintptr_t>(keys), K) ||
        !write_blob(lay.f_values, reinterpret_cast<uintptr_t>(values), K) ||
        !write_blob(lay.f_buffs, reinterpret_cast<uintptr_t>(records), total_records)) {
        return fail("filtered buff capture header is out of 32-bit reach of its records");
    }

    // Validate before publishing: every bucket stays within [0, K] and every value is strictly < total_records
    // (CaptureOne uses unsigned `ja` against buffs.count, so never emit def_idx >= total_records).
    for (uint32_t bucket = 0; bucket < B; ++bucket) {
        if (uint64_t{start[bucket]} + count[bucket] > K) {
            return fail("filtered buff capture map bucket " + std::to_string(bucket) + " out of range");
        }
    }
    for (uint32_t k = 0; k < K; ++k) {
        if (values[k] >= total_records) {
            return fail("filtered buff capture map value " + std::to_string(values[k]) + " >= " + std::to_string(total_records));
        }
    }

    if (out_header) *out_header = reinterpret_cast<uintptr_t>(blk);
    return true;
}

// A single publication pairs the resource and its replacement even across world changes. Pinning it never
// holds a lock into the game. A nested capture keeps the original table and cannot dislodge the outer pin.
class CaptureSwapState {
    struct Table {
        uintptr_t orig, header;
        std::unique_ptr<uint8_t[]> data;
    };
    using Ref = std::shared_ptr<const Table>;

   public:
    struct Pin {
        Ref table;
        bool busy = false;

        void after(uintptr_t header) noexcept {
            // Keep the allocation for subsequent AFTER/OBSERVE readers of the same arguments. The next
            // mid on this thread replaces it. If AFTER never ran, fail closed on this thread.
            if (table && table->header == header) busy = false;
        }
    };

    void publish(uintptr_t orig, uintptr_t hdr, std::unique_ptr<uint8_t[]> data = {}) {
        if (!orig || !hdr) return clear();
        current_.store(std::make_shared<Table>(Table{orig, hdr, std::move(data)}), std::memory_order_release);
    }

    void clear() noexcept { current_.store(nullptr, std::memory_order_release); }

    uintptr_t orig() const noexcept {
        auto p = current_.load(std::memory_order_acquire);
        return p ? p->orig : 0;
    }
    uintptr_t header() const noexcept {
        auto p = current_.load(std::memory_order_acquire);
        return p ? p->header : 0;
    }
    uint64_t swaps() const noexcept { return swaps_.load(std::memory_order_relaxed); }
    uint64_t passthrough() const noexcept { return passthrough_.load(std::memory_order_relaxed); }
    uint64_t unexpected_r8() const noexcept { return unexpected_r8_.load(std::memory_order_relaxed); }

    void on_mid(KilnRegisters* regs, Pin& pin) noexcept {
        if (!regs) return;
        if (pin.busy || !(pin.table = current_.load(std::memory_order_acquire))) {
            passthrough_.fetch_add(1, std::memory_order_relaxed);
            return;
        }
        if (regs->r8 != pin.table->orig || regs->r12 != regs->r8) {
            unexpected_r8_.fetch_add(1, std::memory_order_relaxed);
            return;
        }
        pin.busy = true;
        regs->r8 = pin.table->header;
        swaps_.fetch_add(1, std::memory_order_relaxed);
    }

   private:
    std::atomic<Ref> current_;
    std::atomic<uint64_t> swaps_{0};
    std::atomic<uint64_t> passthrough_{0};
    std::atomic<uint64_t> unexpected_r8_{0};
};

inline CaptureSwapState& global_swap() noexcept {
    static CaptureSwapState s;
    return s;
}

// Null-safe hook bridges so standalone host tests compiling gamedata_clones.cpp without store.cpp or
// gamedata_buff_capture.cpp have zero unresolved external symbols.
inline std::atomic<bool (*)(uintptr_t, Slot*)>& slot_copy_fn() noexcept {
    static std::atomic<bool (*)(uintptr_t, Slot*)> fn{nullptr};
    return fn;
}

inline std::atomic<uint64_t (*)(bool)>& buff_revision_fn() noexcept {
    static std::atomic<uint64_t (*)(bool)> fn{nullptr};
    return fn;
}

inline std::atomic<bool>& hook_armed_flag() noexcept {
    static std::atomic<bool> on{false};
    return on;
}

// Runtime entry point (defined in gamedata_buff_capture.cpp; called from content.cpp on_ready).
void arm(const KilnApi* api, KilnOwner owner);

}  // namespace kc::gd::buff_capture
