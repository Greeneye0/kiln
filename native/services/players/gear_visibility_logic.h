// SPDX-License-Identifier: MIT
// Pure, portable logic for per-slot gear visibility over keen::ecs::PlayerState.playerStateMask.
// Zero Windows or engine dependencies: host-tested under ASan/UBSan in tests/gear_visibility_test.cpp.
#pragma once

#include <array>
#include <cstdint>
#include <cstring>
#include <string>
#include <string_view>

#include "services/kiln_caps.h"
#include "services/kiln_playerstate.h"
#include "services/kiln_world.h"

namespace kiln::playerstate::gear {

inline constexpr size_t kGearSlotCount = 5;

struct GearSlotDef {
    uint32_t abi_bit;
    std::string_view flag_name;
};

// Ordered to match KILN_GEAR_SLOT_* bit positions 0..4; game bit numbers come from kiln.types by name.
inline constexpr std::array<GearSlotDef, kGearSlotCount> kGearSlots = {{
    {KILN_GEAR_SLOT_HELMET, "HideHelmet"},
    {KILN_GEAR_SLOT_UPPER_BODY, "HideUpperbodyArmour"},
    {KILN_GEAR_SLOT_LOWER_BODY, "HideLowerbodyArmour"},
    {KILN_GEAR_SLOT_FEET, "HideFeetArmour"},
    {KILN_GEAR_SLOT_GLOVES, "HideGloves"},
}};

// Runtime-resolved layout of keen::ecs::PlayerState.playerStateMask and the five keen::ecs::PlayerFlags Hide* bits.
struct GearLayout {
    bool valid = false;
    uint32_t component_size = 0;
    uint64_t mask_offset = 0;
    uint32_t mask_size = 0;
    std::array<uint8_t, kGearSlotCount> bits{};  // reflected bit index (0..31) for each kGearSlots entry
    uint32_t all_bits_mask = 0;                  // union of (1u << bits[i]) for i in 0..4
};

// Validates a candidate layout populated from kiln.types (or a test fixture). Fails closed on any mismatch.
inline bool validate_layout(uint32_t component_size, uint64_t mask_offset, uint32_t mask_size,
                            const std::array<int64_t, kGearSlotCount>& raw_bits, GearLayout* out, std::string* why) {
    if (out) *out = {};
    if (why) why->clear();
    if (component_size == 0) {
        if (why) *why = "keen::ecs::PlayerState is missing from the game's reflection";
        return false;
    }
    if (mask_size != sizeof(uint32_t)) {
        if (why) *why = "keen::ecs::PlayerState.playerStateMask is missing or is not 4 bytes";
        return false;
    }
    if (mask_offset > component_size || mask_size > component_size - mask_offset) {
        if (why) *why = "keen::ecs::PlayerState.playerStateMask lies outside PlayerState";
        return false;
    }
    GearLayout l{};
    l.component_size = component_size;
    l.mask_offset = mask_offset;
    l.mask_size = mask_size;
    uint32_t used = 0;
    for (size_t i = 0; i < kGearSlotCount; ++i) {
        const int64_t b = raw_bits[i];
        if (b < 0 || b >= 32) {
            if (why) {
                *why = "keen::ecs::PlayerFlags.";
                *why += kGearSlots[i].flag_name;
                *why += " is missing or outside a 32-bit mask";
            }
            return false;
        }
        const uint32_t bit_mask = uint32_t{1} << static_cast<uint32_t>(b);
        if ((used & bit_mask) != 0) {
            if (why) {
                *why = "keen::ecs::PlayerFlags.";
                *why += kGearSlots[i].flag_name;
                *why += " collides with another gear visibility flag";
            }
            return false;
        }
        used |= bit_mask;
        l.bits[i] = static_cast<uint8_t>(b);
    }
    l.all_bits_mask = used;
    l.valid = true;
    if (out) *out = l;
    return true;
}

inline bool valid_slot_mask(uint32_t mask) {
    return mask != 0 && (mask & ~static_cast<uint32_t>(KILN_GEAR_SLOT_ALL)) == 0;
}

inline bool valid_hidden_value(uint32_t hidden) {
    return (hidden & ~static_cast<uint32_t>(KILN_GEAR_SLOT_ALL)) == 0;
}

// Extracts the KILN_GEAR_SLOT_* hidden mask from a raw PlayerState.playerStateMask word.
inline uint32_t extract_hidden(const GearLayout& layout, uint32_t raw_mask) {
    if (!layout.valid) return 0;
    uint32_t hidden = 0;
    for (size_t i = 0; i < kGearSlotCount; ++i) {
        if ((raw_mask & (uint32_t{1} << layout.bits[i])) != 0) hidden |= kGearSlots[i].abi_bit;
    }
    return hidden;
}

// Applies `hidden` for ONLY the slots selected in `slot_mask`, preserving every other bit in `raw_mask`
// (gameplay flags, untouched gear visibility slots, and any future bits).
inline uint32_t apply_hidden(const GearLayout& layout, uint32_t raw_mask, uint32_t slot_mask, uint32_t hidden) {
    if (!layout.valid) return raw_mask;
    uint32_t clear_bits = 0;
    uint32_t set_bits = 0;
    for (size_t i = 0; i < kGearSlotCount; ++i) {
        const uint32_t abi = kGearSlots[i].abi_bit;
        if ((slot_mask & abi) == 0) continue;
        const uint32_t game_bit = uint32_t{1} << layout.bits[i];
        clear_bits |= game_bit;
        if ((hidden & abi) != 0) set_bits |= game_bit;
    }
    return (raw_mask & ~clear_bits) | set_bits;
}

// Applies gear visibility directly onto a component byte buffer copy (inside kiln.world's change callback).
// Returns false without modifying `data` if the live size differs from the validated layout.
inline bool apply_component_bytes(const GearLayout& layout, uint8_t* data, uint32_t size,
                                  uint32_t slot_mask, uint32_t hidden,
                                  uint32_t* before_hidden, uint32_t* after_hidden, bool* changed) {
    if (before_hidden) *before_hidden = 0;
    if (after_hidden) *after_hidden = 0;
    if (changed) *changed = false;
    if (!layout.valid || !data || size != layout.component_size || !valid_slot_mask(slot_mask) || !valid_hidden_value(hidden)) return false;
    if (layout.mask_offset > size || layout.mask_size > size - layout.mask_offset) return false;
    uint32_t current = 0;
    std::memcpy(&current, data + layout.mask_offset, sizeof current);
    const uint32_t next = apply_hidden(layout, current, slot_mask, hidden);
    if (before_hidden) *before_hidden = extract_hidden(layout, current);
    if (after_hidden) *after_hidden = extract_hidden(layout, next);
    if (next != current) {
        std::memcpy(data + layout.mask_offset, &next, sizeof next);
        if (changed) *changed = true;
    }
    return true;
}

// Exact session equality across world replacement, connection reuse, peer change, and join step.
inline bool same_session(const KilnPlayerInputSession& a, const KilnPlayerInputSession& b) {
    return a.world_session != 0 && a.entity != 0 && a.connection != 0 &&
           a.world_session == b.world_session &&
           a.joined_step == b.joined_step &&
           a.entity == b.entity &&
           a.connection == b.connection &&
           a.peer == b.peer;
}

// Per-bit verification: compares ONLY the slots named in `slot_mask` against `requested_hidden`,
// ignoring unrelated PlayerState fields and gameplay bits that game programs legitimately update each step.
inline bool verify_kept_bits(const GearLayout& layout, uint32_t live_raw_mask,
                             uint32_t slot_mask, uint32_t requested_hidden) {
    if (!layout.valid || !valid_slot_mask(slot_mask)) return false;
    const uint32_t live_hidden = extract_hidden(layout, live_raw_mask);
    return (live_hidden & slot_mask) == (requested_hidden & slot_mask);
}

// Translates a kiln.world tracked-write status + local guard flags into KILN_GEAR_WRITE_*.
inline uint32_t map_write_status(uint32_t world_status, bool stale_session, bool out_of_range) {
    if (stale_session) return KILN_GEAR_WRITE_STALE_SESSION;
    if (out_of_range) return KILN_GEAR_WRITE_OUT_OF_RANGE;
    switch (world_status) {
        case KILN_WORLD_WRITE_DONE: return KILN_GEAR_WRITE_WRITTEN;
        case KILN_WORLD_WRITE_UNCHANGED: return KILN_GEAR_WRITE_UNCHANGED;
        case KILN_WORLD_WRITE_NO_COMPONENT: return KILN_GEAR_WRITE_NO_COMPONENT;
        case KILN_WORLD_WRITE_OUT_OF_RANGE: return KILN_GEAR_WRITE_OUT_OF_RANGE;
        case KILN_WORLD_WRITE_REFUSED: return KILN_GEAR_WRITE_REFUSED;
        case KILN_WORLD_WRITE_FAULTED: return KILN_GEAR_WRITE_FAULTED;
        case KILN_WORLD_WRITE_NOT_DECLARED:
        case KILN_WORLD_WRITE_DROPPED:
        default:
            return KILN_GEAR_WRITE_DROPPED;
    }
}

// Translates kiln.world's save/replication metadata flags into KILN_GEAR_FLAG_* (never copies whole-component CHECKED/KEPT).
inline uint32_t map_tracking_flags(uint32_t world_flags) {
    uint32_t f = 0;
    if ((world_flags & KILN_WORLD_WROTE_BITS_KNOWN) != 0) f |= KILN_GEAR_FLAG_BITS_KNOWN;
    if ((world_flags & KILN_WORLD_WROTE_SAVED) != 0) f |= KILN_GEAR_FLAG_SAVED;
    if ((world_flags & KILN_WORLD_WROTE_REPLICATED) != 0) f |= KILN_GEAR_FLAG_REPLICATED;
    return f;
}

struct GearCapRow {
    uint32_t state = KILN_CAP_UNAVAILABLE;
    uint32_t reason = KILN_CAP_REASON_NONE;
    std::string text;
};

// Derives the players.gear_visibility capability row from service presence, reflection state, and tracked-write state.
inline GearCapRow capability_row(bool has_world_writes, bool has_players_records, bool has_types_service,
                                 bool types_populated, bool layout_ok, std::string_view layout_why,
                                 bool server_world_live, uint32_t write_state, std::string_view write_why) {
    if (!has_world_writes)
        return {KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, "needs kiln.world tracked writes"};
    if (!has_players_records)
        return {KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING, "players.records is unavailable on this build"};
    if (!has_types_service)
        return {KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, "needs kiln.types to resolve PlayerState.playerStateMask"};
    if (!types_populated)
        return {KILN_CAP_PENDING, KILN_CAP_REASON_SESSION, "waits for kiln.types to load the game's reflection"};
    if (!layout_ok) {
        return {KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
                layout_why.empty() ? std::string("PlayerState.playerStateMask or PlayerFlags.Hide* did not resolve")
                                   : std::string(layout_why)};
    }
    if (write_state == KILN_WORLD_WRITES_PENDING || !server_world_live)
        return {KILN_CAP_PENDING, KILN_CAP_REASON_SESSION, "waits for a running server world (writes require server authority)"};
    if (write_state != KILN_WORLD_WRITES_READY) {
        const uint32_t r = write_state == KILN_WORLD_WRITES_UNKNOWN ? KILN_CAP_REASON_SYMBOL_MISSING : KILN_CAP_REASON_FAULTED;
        return {KILN_CAP_UNAVAILABLE, r,
                write_why.empty() ? std::string("PlayerState tracked write is not ready on this server world")
                                  : std::string(write_why)};
    }
    return {KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE,
            "per-slot gear visibility read and tracked PlayerState.playerStateMask write on the server world"};
}

}  // namespace kiln::playerstate::gear
