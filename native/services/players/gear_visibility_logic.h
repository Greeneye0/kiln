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

// ---- The player's own Hide settings: where the game takes the flags from, and the hold on them ----
// The game's `player_control_not_predicted` calls, for every ready player and every step, a helper that sets each
// PlayerState.playerStateMask Hide* bit (PlayerFlags 20..24) to the matching bit of PlayerInput.fromClientSettings.flags
// (keen::ecs::PlayerSettingFlags 6..10), the Hide settings the player's client sends with its input. A write to PlayerState
// alone is therefore undone in the next step. Kiln keeps the requested slots in PlayerInput's copy instead, right after the
// game's input copy and before any program (docs/re/player-state.md, "Hide settings").

// Runtime-resolved layout of keen::ecs::PlayerInput.fromClientSettings.flags and the five PlayerSettingFlags Hide* bits.
struct SettingsLayout {
    bool valid = false;
    uint32_t input_size = 0;      // sizeof(keen::ecs::PlayerInput) on this build
    uint64_t flags_offset = 0;    // offset of fromClientSettings.flags (a 16-bit mask) inside PlayerInput
    std::array<uint8_t, kGearSlotCount> bits{};  // reflected bit index (0..15) for each kGearSlots entry
};

// Validates a candidate settings layout from kiln.types (or a test fixture). Fails closed on any mismatch.
// `settings_offset`/`settings_size`: PlayerInput.fromClientSettings; `flags_offset`/`flags_size`: flags inside it.
inline bool validate_settings_layout(uint32_t input_size, uint64_t settings_offset, uint32_t settings_size,
                                     uint64_t flags_offset, uint32_t flags_size,
                                     const std::array<int64_t, kGearSlotCount>& raw_bits, SettingsLayout* out,
                                     std::string* why) {
    if (out) *out = {};
    if (why) why->clear();
    auto fail = [&](const char* text) {
        if (why) *why = text;
        return false;
    };
    if (input_size == 0) return fail("keen::ecs::PlayerInput is missing from the game's reflection");
    if (settings_size == 0 || settings_offset > input_size || settings_size > input_size - settings_offset)
        return fail("keen::ecs::PlayerInput.fromClientSettings is missing or lies outside PlayerInput");
    if (flags_size != sizeof(uint16_t) || flags_offset > settings_size || flags_size > settings_size - flags_offset)
        return fail("keen::ecs::ClientPlayerSettings.flags is missing or is not 2 bytes");
    SettingsLayout l{};
    l.input_size = input_size;
    l.flags_offset = settings_offset + flags_offset;
    uint32_t used = 0;
    for (size_t i = 0; i < kGearSlotCount; ++i) {
        const int64_t b = raw_bits[i];
        if (b < 0 || b >= 16) return fail("a keen::ecs::PlayerSettingFlags Hide* flag is missing or outside a 16-bit mask");
        const uint32_t bit_mask = uint32_t{1} << static_cast<uint32_t>(b);
        if ((used & bit_mask) != 0) return fail("two keen::ecs::PlayerSettingFlags Hide* flags share a bit");
        used |= bit_mask;
        l.bits[i] = static_cast<uint8_t>(b);
    }
    l.valid = true;
    if (out) *out = l;
    return true;
}

// The KILN_GEAR_SLOT_* hidden mask a raw PlayerInput.fromClientSettings.flags word asks for.
inline uint32_t extract_settings_hidden(const SettingsLayout& layout, uint16_t raw) {
    if (!layout.valid) return 0;
    uint32_t hidden = 0;
    for (size_t i = 0; i < kGearSlotCount; ++i) {
        if ((raw & (uint32_t{1} << layout.bits[i])) != 0) hidden |= kGearSlots[i].abi_bit;
    }
    return hidden;
}

// Sets ONLY the selected slots of a raw settings word to `hidden`; every other setting bit stays as the client sent it.
inline uint16_t apply_settings_hidden(const SettingsLayout& layout, uint16_t raw, uint32_t slot_mask, uint32_t hidden) {
    if (!layout.valid) return raw;
    uint32_t word = raw;
    for (size_t i = 0; i < kGearSlotCount; ++i) {
        const uint32_t abi = kGearSlots[i].abi_bit;
        if ((slot_mask & abi) == 0) continue;
        const uint32_t game_bit = uint32_t{1} << layout.bits[i];
        word = (hidden & abi) != 0 ? (word | game_bit) : (word & ~game_bit);
    }
    return static_cast<uint16_t>(word);
}

// What Kiln holds for one player's connection: the slots (mask), the state each is held in (hidden, within mask), and for
// each slot the request that holds it now (job, 0 = none recorded), so a request that fails takes back only its own slots.
struct SettingsHold {
    KilnPlayerInputSession session{};
    uint32_t mask = 0;
    uint32_t hidden = 0;
    std::array<uint64_t, kGearSlotCount> job{};
};

inline bool hold_empty(const SettingsHold& h) { return h.mask == 0; }

// Adds a request to a hold. A hold of another connection (the player left, the slot changed hands) is replaced, not
// merged; a later request for a slot replaces that slot's earlier one. `job`: the request's id (0 when untracked).
inline void merge_hold(SettingsHold& h, const KilnPlayerInputSession& live, uint32_t slot_mask, uint32_t hidden,
                       uint64_t job = 0) {
    if (!same_session(h.session, live)) h = SettingsHold{live, 0, 0, {}};
    h.mask |= slot_mask;
    h.hidden = (h.hidden & ~slot_mask) | (hidden & slot_mask);
    for (size_t i = 0; i < kGearSlotCount; ++i)
        if ((slot_mask & kGearSlots[i].abi_bit) != 0) h.job[i] = job;
}

// Takes slots out of a hold: the player's own Hide settings decide them again from the next step. `job` 0: every slot in
// `slot_mask` (a mod handing them back). `job` non-zero: only the slots that request still holds, those no later request
// replaced (a request that failed after it was held). Returns the slots taken out; an emptied hold is reset.
inline uint32_t release_hold(SettingsHold& h, uint32_t slot_mask, uint64_t job = 0) {
    uint32_t out = 0;
    for (size_t i = 0; i < kGearSlotCount; ++i) {
        const uint32_t abi = kGearSlots[i].abi_bit;
        if ((slot_mask & abi) == 0 || (h.mask & abi) == 0 || (job != 0 && h.job[i] != job)) continue;
        h.mask &= ~abi;
        h.hidden &= ~abi;
        h.job[i] = 0;
        out |= abi;
    }
    if (h.mask == 0) h = SettingsHold{};
    return out;
}

// Applies a hold to one raw settings word. Returns true and updates *raw when a held slot differed.
inline bool hold_apply(const SettingsLayout& layout, const SettingsHold& h, uint16_t* raw) {
    if (!layout.valid || !raw || h.mask == 0) return false;
    const uint16_t next = apply_settings_hidden(layout, *raw, h.mask, h.hidden);
    if (next == *raw) return false;
    *raw = next;
    return true;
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
