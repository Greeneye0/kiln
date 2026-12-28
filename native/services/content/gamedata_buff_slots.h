// SPDX-License-Identifier: MIT
// gate: binder definitions (portable host-tested model of the 128-row player Buff room: window policy, lookup, removal, cleanup, predicates, capture selection, owner directory and refusal ring)
// kiln.content: player Buff slot room (0.2.0-dev.33.38; design out/buff-slots-3338/DESIGN.md). The game keeps 16 generic Buff
// rows inline in keen::ecs::BuffContainer; on a server world (dedicated server or host) Kiln keeps those 16 as a window and
// up to 112 more rows per player in fixed, non-moving per-owner memory (128 total). Debuff stays 16, and Food, Rested,
// TerrainDebuff and non-players are untouched.
// This header holds the whole mechanism over a guarded memory reader/writer (portable, host-tested under ASan/UBSan + TSan).
// gamedata_buff_slots.cpp binds it to the running game's hooks, reflection, players and kiln.internal.buff_room v1 service.
#pragma once

#include <algorithm>
#include <array>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <memory>
#include <mutex>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

#include "gamedata_span_arena.h"  // MemoryOps and its guarded default
#include "services/kiln_buff_room.h"
#include "services/kiln_hooks.h"

namespace kc::gd::buff_slots {

inline constexpr uint32_t kWindow = KILN_BUFF_ROOM_WINDOW;        // 16 physical Buff rows
inline constexpr uint32_t kBank = KILN_BUFF_ROOM_BANK;            // 112 Kiln bank rows
inline constexpr uint32_t kCapacity = KILN_BUFF_ROOM_CAPACITY;    // 128 total
inline constexpr uint32_t kSavedLimit = KILN_BUFF_ROOM_SAVED;     // 16 saved in character file
inline constexpr uint32_t kMaxOwners = 64u;                       // kiln-game-value: not a game value: Kiln's fixed player slab cap
inline constexpr uint32_t kRefusalCap = 64u;                      // kiln-game-value: not a game value: kiln_buff_room.h refusal ring size
inline constexpr uint32_t kMaxPlayerEntity = 1023u;               // kiln-game-value: not a game value: Kiln's reserved player entity range (kiln_api.h)
inline constexpr uint8_t kFindSlotOk = 0u;                        // kiln-game-value: sigdb @gamedata/BuffFindSlot.layout
inline constexpr uint8_t kFindSlotMiss = 0x1Fu;                   // kiln-game-value: sigdb @gamedata/BuffFindSlot.layout

// Exact 12-byte keen::ecs::BuffInstance layout (checked against sigdb + reflection via Layout::valid()).
struct BuffRow {
    uint32_t entity = 0;  // +0: buffEntityId
    uint32_t type = 0;    // +4: typeId
    uint32_t state = 0;   // +8: low byte is cleansed flag (+8); upper bytes preserved verbatim

    bool occupied() const noexcept { return entity != 0; }
    bool cleansed() const noexcept { return (state & 0xFFu) != 0; }
    bool has_type() const noexcept { return type != 0; }
    bool truly_empty() const noexcept { return entity == 0 && type == 0 && !cleansed(); }
    void clear() noexcept {
        entity = 0;
        type = 0;
        state = 0;
    }
    void set_cleansed() noexcept { state = (state & ~0xFFu) | 1u; }
};
// kiln-game-value: kiln.types keen::ecs::BuffInstance
static_assert(sizeof(BuffRow) == 12 && alignof(BuffRow) == 4, "BuffRow must match keen::ecs::BuffInstance (12 bytes)");

// Exact 16-byte Result16 written by FindSlot (out RCX).
struct FindSlotResult {
    uint8_t status = kFindSlotMiss;  // +0: 0 ok, 0x1f miss
    uint8_t pad0[3] = {};
    uint32_t zero = 0;               // +4: always 0
    BuffRow* slot = nullptr;         // +8: matched or free row, or nullptr on miss
};
// kiln-game-value: sigdb @gamedata/BuffFindSlot.layout
static_assert(sizeof(FindSlotResult) == 16 && offsetof(FindSlotResult, slot) == 8, "FindSlotResult is 16 bytes");

// Immutable zero row handed to read-only CanUseBuff when the window is full but the bank has capacity.
inline const BuffRow kImmutableEmptyRow{};

namespace detail {
KC_SPAN_NOINLINE inline bool write_bytes(uintptr_t addr, const void* src, size_t n, void*) {
    if (!addr || !src) return false;
#ifdef _WIN32
    __try {
        std::memcpy(reinterpret_cast<void*>(addr), src, n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
#else
    std::memcpy(reinterpret_cast<void*>(addr), src, n);
    return true;
#endif
}
}  // namespace detail

inline span_arena::MemoryOps default_memory_ops() noexcept {
    return {&span_arena::detail::default_read, &detail::write_bytes, nullptr};
}

// Offsets and sizes verified on the running build from sigdb captures and reflection (TypeByHash).
struct Layout {
    // keen::ecs::BuffContainer (472 bytes)
    int64_t container_size = -1;
    int64_t food_off = -1;
    int64_t buffs_off = -1;
    int64_t debuffs_off = -1;
    int64_t rested_off = -1;
    int64_t terrain_off = -1;
    int64_t extended_food_off = -1;
    int64_t row_stride = -1;
    int64_t row_type_off = -1;
    int64_t row_cleansed_off = -1;
    int64_t window_count = -1;
    int64_t window_bytes = -1;

    // keen::BuffType + keen::BuffSlotType::Buff
    int64_t buff_type_size = -1;
    int64_t bt_id_off = -1;
    int64_t bt_slot_off = -1;
    int64_t bt_hide_ui_off = -1;
    int64_t bt_show_tag_off = -1;
    int64_t bt_same_gem_off = -1;
    int64_t bt_color_off = -1;
    int64_t bt_hide_dur_off = -1;
    int64_t bt_saved_off = -1;
    int64_t group_buff = -1;

    // keen::BuffTypeCollectionResource (CaptureOne's registry argument [rbp+0x90])
    int64_t coll_entries_off = -1;
    int64_t coll_keys_off = -1;
    int64_t coll_values_off = -1;
    int64_t coll_buffs_off = -1;

    // World storage
    int64_t world_storage = -1;
    int64_t storage_kind = -1;

    bool valid() const noexcept {
        if (row_stride != static_cast<int64_t>(sizeof(BuffRow))) return false;
        if (row_type_off != static_cast<int64_t>(offsetof(BuffRow, type))) return false;
        if (row_cleansed_off != static_cast<int64_t>(offsetof(BuffRow, state))) return false;
        if (window_count != static_cast<int64_t>(kWindow)) return false;
        if (window_bytes != window_count * row_stride) return false;
        if (food_off < 0 || buffs_off < food_off + 4 * row_stride) return false;
        if (debuffs_off < buffs_off + window_bytes) return false;
        if (rested_off < debuffs_off + window_bytes) return false;
        if (terrain_off < rested_off + row_stride) return false;
        if (extended_food_off < terrain_off + row_stride) return false;
        if (container_size < extended_food_off + 1 || container_size > 0x4000) return false;

        if (buff_type_size < 0x50 || buff_type_size > 0x2000 || (buff_type_size % 8) != 0) return false;
        if (bt_id_off != 0 || bt_slot_off < 4 || bt_slot_off >= buff_type_size) return false;
        if (bt_hide_ui_off < 0 || bt_hide_ui_off >= buff_type_size) return false;
        if (bt_show_tag_off < 0 || bt_show_tag_off >= buff_type_size) return false;
        if (bt_same_gem_off < 0 || bt_same_gem_off >= buff_type_size) return false;
        if (bt_color_off < 0 || bt_color_off + 4 > buff_type_size) return false;
        if (bt_hide_dur_off < 0 || bt_hide_dur_off >= buff_type_size) return false;
        if (bt_saved_off < 0 || bt_saved_off >= buff_type_size) return false;
        if (group_buff < 0 || group_buff > 16) return false;

        if (coll_entries_off < 0 || coll_keys_off < 0 || coll_values_off < 0 || coll_buffs_off < 0) return false;
        if (coll_entries_off > 0x100 || coll_keys_off > 0x100 || coll_values_off > 0x100 || coll_buffs_off > 0x100) return false;
        if (world_storage < 0 || storage_kind < 0) return false;
        return true;
    }
};

// Effective metadata for one BuffType definition (including runtime edits and client-key dependency sets).
struct BuffMeta {
    uint32_t type_id = 0;
    uint8_t slot = 0;
    bool known = false;
    bool is_saved = false;
    bool hide_in_ui = false;
    bool show_as_tag = false;
    bool requires_same_gem = false;
    bool has_color = false;
    bool hide_duration_in_ui = false;
    bool interaction_key = false;  // enabled InteractionLock buff key
    bool preflight_key = false;    // ItemInfo.equipment.appliedBuff key
    bool placeholder = false;      // a saved stand-in can wait in the bank

    bool display_relevant() const noexcept {
        if (!known) return true;
        return !hide_in_ui || show_as_tag || requires_same_gem || has_color;
    }
    bool client_sensitive() const noexcept { return interaction_key || preflight_key; }
    // Protected in the window: client decisions (interaction/preflight keys), saved effects, or unknown definitions.
    bool is_protected() const noexcept { return !known || client_sensitive() || (is_saved && !placeholder); }
    bool safely_hidden_unsaved(uint8_t group_buff) const noexcept {
        return known && slot == group_buff && !client_sensitive() && !is_saved && !display_relevant();
    }

    // Priority class (smaller = higher priority to stay in the 16-row physical window):
    //   0: interaction key
    //   1: other preflight key (ItemInfo.equipment.appliedBuff)
    //   2: remaining saved effect
    //   3: unknown/uncertain definition (protected, never safely hidden)
    //   4: display-relevant unsaved with visible timer
    //   5: display-relevant unsaved with hidden timer (worn gear, perks: hideDurationInUi)
    //   6: safely hidden unsaved (first to spill)
    uint8_t priority_class() const noexcept {
        if (interaction_key) return 0;
        if (preflight_key) return 1;
        if (is_saved && !placeholder) return 2;
        if (!known) return 3;
        if (display_relevant()) return hide_duration_in_ui ? 5 : 4;
        return 6;
    }
};

// Immutable policy snapshot rebuilt whenever content publishes or changes.
struct PolicySnapshot {
    bool valid = false;
    uint8_t group_buff = 1;
    std::string why;  // non-empty when !valid
    std::unordered_map<uint32_t, BuffMeta> by_id;
    std::unordered_set<uint32_t> placeholders;

    BuffMeta meta_of(uint32_t type_id) const {
        if (const auto it = by_id.find(type_id); it != by_id.end()) {
            auto m = it->second;
            // A live generic row can outlast an edit of its definition. Keep its
            // save/interaction flags, but never assume it is safe to hide.
            if (m.slot != group_buff) m.known = false;
            return m;
        }
        BuffMeta u{};
        u.type_id = type_id;
        u.known = false;
        return u;
    }
};

// Preserve physical order and fill holes from the bank as before. At overflow give the last selected
// stand-in's place to the next real effect, even on a capture before the first cleanup. Scratch only.
struct SavedOrder {
    const PolicySnapshot& policy;
    struct StandIn { uint32_t index, type; };
    std::array<StandIn, kWindow> selected{};
    uint32_t n = 0, first_omitted = 0;

    uint32_t select(uint32_t index, uint32_t type) {
        const bool placeholder = !policy.placeholders.empty() && policy.placeholders.contains(type);
        if (index < kWindow) {
            if (placeholder) selected[n++] = {index, type};
        } else if (!placeholder && n) {
            first_omitted = selected[--n].type;
            return selected[n].index;
        } else if (!first_omitted) first_omitted = type;
        return index;
    }
};

// The buffs an enabled InteractionLock or an equipped item asks for: read from every template and item.
struct PolicyKeys {
    std::unordered_set<uint32_t> interaction, preflight;
    bool operator==(const PolicyKeys&) const = default;
};

// Reading them takes 9 to 16 ms on a server, so while a world runs it is spread over its steps: step() visits at most `budget`
// entries. want() asks for a pass; asked again during one, another follows it, so a change is never missed and a mod that
// changes a template in every step cannot keep a pass from ending. Pre only.
class KeyScan {
   public:
    void want() { wanted_ = true; }
    bool idle() const { return !wanted_ && !running_; }
    void reset() { wanted_ = running_ = false, at_ = 0, next_ = {}; }
    // begin() -> size_t: the entries of a new pass; visit(size_t entry, PolicyKeys&). True when a pass ended: take() has it.
    template <class Begin, class Visit>
    bool step(size_t budget, Begin&& begin, Visit&& visit) {
        if (!running_) {
            if (!wanted_) return false;
            wanted_ = false, running_ = true, at_ = 0, next_ = {};
            total_ = begin();
        }
        for (; budget && at_ < total_; --budget) visit(at_++, next_);
        if (at_ < total_) return false;
        running_ = false;
        return true;
    }
    PolicyKeys take() { return std::exchange(next_, {}); }

   private:
    bool wanted_ = false, running_ = false;
    size_t at_ = 0, total_ = 0;
    PolicyKeys next_;
};

// Bounded 64-entry refusal ring (kiln_buff_room.h: newest 64 kept, oldest overwritten). Thread-safe on any thread.
class RefusalRing {
   public:
    void push(const KilnBuffRoomRefusal& r) {
        std::lock_guard lock(mu_);
        if (count_ == kRefusalCap) {
            head_ = (head_ + 1u) % kRefusalCap;
            --count_;
        }
        const uint32_t tail = (head_ + count_) % kRefusalCap;
        buf_[tail] = r;
        ++count_;
    }

    KilnResult take(KilnBuffRoomRefusal* out, uint32_t cap, uint32_t* count) {
        if (!count || (cap > 0 && !out)) return KILN_ERR_INVALID_ARGUMENT;
        std::lock_guard lock(mu_);
        const uint32_t n = std::min(cap, count_);
        for (uint32_t i = 0; i < n; ++i) {
            out[i] = buf_[(head_ + i) % kRefusalCap];
        }
        head_ = (head_ + n) % kRefusalCap;
        count_ -= n;
        *count = n;
        return KILN_OK;
    }

    uint32_t size() const {
        std::lock_guard lock(mu_);
        return count_;
    }

    void clear() {
        std::lock_guard lock(mu_);
        head_ = 0;
        count_ = 0;
    }

   private:
    mutable std::mutex mu_;
    std::array<KilnBuffRoomRefusal, kRefusalCap> buf_{};
    uint32_t head_ = 0;
    uint32_t count_ = 0;
};

// Lookup outcome for FindSlot pre-CALL mid hooks (ApplyBuffCore and CanUseBuff).
enum class LookupAction : uint8_t {
    Fallthrough,  // not handled: execute the game's original CALL FindSlot once
    Handled,      // handled: fill Result16 from `result`, set RAX = out, skip the 5-byte CALL
};

struct LookupOutcome {
    LookupAction action = LookupAction::Fallthrough;
    FindSlotResult result{};
    bool refused_full = false;  // true on a genuine non-forced new-Buff capacity miss (128/128, or 16/16 when off)
};

// Cleanup exit outcome for update_buffcontainer mid hook.
struct CleanupOutcome {
    bool jump_to_bank = false;     // first exit with populated bank: set RSI = bank_ptr, R14 = bank_count, jump to loop body
    BuffRow* bank_ptr = nullptr;
    uint32_t bank_count = 0;
    bool dirty_window = false;     // placement modified a physical window row -> OR 1 into R15B
    bool window_saturated = false; // U < 128 yet window_used == 16 (all 16 protected)
    bool client_keys_over16 = false;
    uint32_t saved_over = 0;
    uint32_t first_omitted_saved = 0;
};

// Capture mid outcome for characters/Capture Buff-loop entry.
struct CaptureOutcome {
    bool redirect = false;              // true: set R13 = scratch_ptr
    BuffRow* scratch_ptr = nullptr;     // stable 192-byte per-owner scratch slab
    uint32_t saved_total = 0;
    uint32_t saved_over = 0;
    uint32_t first_omitted_saved = 0;
    bool nested_fault = false;          // nested capture detected on the same owner -> kept stock capture
    bool registry_fault = false;        // unreadable registry or invariant failure -> kept stock capture
};

// Player roster record fed from kiln.players in Pre (or host test).
struct PlayerRecord {
    uint32_t entity = 0;
    uint32_t handle = 0;
    uint64_t account_id = 0;
    uintptr_t container = 0;  // freshly resolved BuffContainer* for this step (0 if absent)
};

// Pure helper: look up `type_id` in CaptureOne's keen::BuffTypeCollectionResource and read `isSaved` (+0x4a).
// Matches server 0x730246..0x730305 / client 0xe35ff6..0xe360b5 exactly, using guarded memory reads.
inline bool capture_type_is_saved(uintptr_t registry, uint32_t type_id, const Layout& l,
                                  const span_arena::MemoryOps& mem, bool* read_error = nullptr) {
    if (read_error) *read_error = false;
    if (!registry || !type_id) return false;
    auto rd_u32 = [&](uintptr_t at, uint32_t* v) { return mem.read(at, v, sizeof *v, mem.user); };
    auto rd_i32 = [&](uintptr_t at, int32_t* v) { return mem.read(at, v, sizeof *v, mem.user); };
    auto rd_u64 = [&](uintptr_t at, uint64_t* v) { return mem.read(at, v, sizeof *v, mem.user); };
    auto rd_u8 = [&](uintptr_t at, uint8_t* v) { return mem.read(at, v, sizeof *v, mem.user); };

    const uintptr_t entries_hdr = registry + static_cast<uintptr_t>(l.coll_entries_off);
    int32_t entries_rel = 0;
    uint32_t bucket_count = 0;
    // kiln-game-value: kiln.types keen::BlobArray (self-relative i32 at +0, u32 count at +4)
    if (!rd_i32(entries_hdr, &entries_rel) || !rd_u32(entries_hdr + 4, &bucket_count)) {
        if (read_error) *read_error = true;
        return false;
    }
    if (bucket_count == 0 || (bucket_count & (bucket_count - 1u)) != 0 || entries_rel == 0) return false;
    const uintptr_t entries_ptr = entries_hdr + static_cast<intptr_t>(entries_rel);
    const uint32_t bidx = type_id & (bucket_count - 1u);
    uint64_t bucket = 0;
    if (!rd_u64(entries_ptr + static_cast<uintptr_t>(bidx) * 8u, &bucket)) {
        if (read_error) *read_error = true;
        return false;
    }
    const uint32_t start = static_cast<uint32_t>(bucket & 0xFFFFFFFFull);
    const uint32_t chain_len = static_cast<uint32_t>(bucket >> 32);
    if (chain_len == 0 || chain_len > 65536u) return false;

    const uintptr_t keys_hdr = registry + static_cast<uintptr_t>(l.coll_keys_off);
    int32_t keys_rel = 0;
    if (!rd_i32(keys_hdr, &keys_rel) || keys_rel == 0) {
        if (read_error) *read_error = true;
        return false;
    }
    const uintptr_t keys_ptr = keys_hdr + static_cast<intptr_t>(keys_rel);

    uint32_t matched_pos = UINT32_MAX;
    for (uint32_t i = 0; i < chain_len; ++i) {
        const uint32_t pos = start + i;
        uint32_t k = 0;
        if (!rd_u32(keys_ptr + static_cast<uintptr_t>(pos) * 4u, &k)) {
            if (read_error) *read_error = true;
            return false;
        }
        if (k == type_id) {
            matched_pos = pos;
            break;
        }
    }
    if (matched_pos == UINT32_MAX) return false;

    const uintptr_t vals_hdr = registry + static_cast<uintptr_t>(l.coll_values_off);
    int32_t vals_rel = 0;
    if (!rd_i32(vals_hdr, &vals_rel) || vals_rel == 0) {
        if (read_error) *read_error = true;
        return false;
    }
    const uintptr_t vals_ptr = vals_hdr + static_cast<intptr_t>(vals_rel);
    uint32_t def_idx = 0;
    if (!rd_u32(vals_ptr + static_cast<uintptr_t>(matched_pos) * 4u, &def_idx)) {
        if (read_error) *read_error = true;
        return false;
    }

    const uintptr_t buffs_hdr = registry + static_cast<uintptr_t>(l.coll_buffs_off);
    int32_t buffs_rel = 0;
    uint32_t buffs_count = 0;
    // kiln-game-value: kiln.types keen::BlobArray (self-relative i32 at +0, u32 count at +4)
    if (!rd_i32(buffs_hdr, &buffs_rel) || !rd_u32(buffs_hdr + 4, &buffs_count)) {
        if (read_error) *read_error = true;
        return false;
    }
    // Note: CaptureOne checks `cmp eax, [rbx+0x1c]; ja skip`, and gamedata_clones never emits def_idx >= buffs_count.
    if (def_idx >= buffs_count || buffs_rel == 0) return false;
    const uintptr_t buffs_ptr = buffs_hdr + static_cast<intptr_t>(buffs_rel);
    const uintptr_t def_addr = buffs_ptr + static_cast<uintptr_t>(def_idx) * static_cast<uintptr_t>(l.buff_type_size);
    uint8_t saved_byte = 0;
    if (!rd_u8(def_addr + static_cast<uintptr_t>(l.bt_saved_off), &saved_byte)) {
        if (read_error) *read_error = true;
        return false;
    }
    return saved_byte != 0;
}

// Fixed, non-moving per-owner state (bank slab + capture scratch + provisional borrow tracking).
struct OwnerSlot {
    mutable std::mutex op_mu;  // short-lived per-owner guard; NEVER held across a game call

    bool in_use = false;
    uint64_t world_epoch = 0;
    uintptr_t world = 0;
    uint32_t entity = 0;
    uint32_t handle = 0;       // connection handle (incarnation)
    uint64_t account_id = 0;  // account when known
    uintptr_t container = 0;   // latest validated BuffContainer* (0 if unknown/stale)
    bool binding_stale = false;

    bool bank_active = false;
    uint32_t hwm = 0;          // occupied high-water mark (0..kBank)
    bool in_bank_loop = false;
    uintptr_t bank_loop_end = 0;

    // Provisional rows handed out by FindSlot in ApplyBuffCore whose entity write may still be in flight.
    uint64_t provisional_lo = 0;  // bits 0..63
    uint64_t provisional_hi = 0;  // bits 64..111
    std::array<uintptr_t, kBank> borrow_rsp{};
    std::array<uint32_t, kBank> borrow_tid{};

    // Capture nesting guard.
    bool capture_busy = false;
    uintptr_t capture_ref = 0;  // CapturesDone builds an EntityRef in its own frame for each call
    uintptr_t capture_rsp = 0;
    uint32_t capture_tid = 0;

    // Session-level diagnostic / rate-limit state.
    bool window_saturated = false;
    bool saved_over_reported = false;
    bool client_keys_over16_warned = false;
    uint64_t last_full_sig = 0, last_full_step = 0;

    alignas(16) std::array<BuffRow, kBank> bank{};              // 1,344 bytes, stable address
    alignas(16) std::array<BuffRow, kWindow> capture_scratch{}; // 192 bytes, stable address

    bool provisional_test(uint32_t i) const noexcept {
        return i < 64u ? ((provisional_lo >> i) & 1ull) != 0 : ((provisional_hi >> (i - 64u)) & 1ull) != 0;
    }
    void provisional_set(uint32_t i, uintptr_t rsp, uint32_t tid) noexcept {
        if (i < 64u) provisional_lo |= (1ull << i);
        else provisional_hi |= (1ull << (i - 64u));
        borrow_rsp[i] = rsp;
        borrow_tid[i] = tid;
    }
    void provisional_clear(uint32_t i) noexcept {
        if (i < 64u) provisional_lo &= ~(1ull << i);
        else provisional_hi &= ~(1ull << (i - 64u));
        borrow_rsp[i] = 0;
        borrow_tid[i] = 0;
    }
    void provisional_clear_all() noexcept {
        provisional_lo = 0;
        provisional_hi = 0;
        borrow_rsp.fill(0);
        borrow_tid.fill(0);
    }
    bool any_provisional() const noexcept { return provisional_lo != 0 || provisional_hi != 0; }

    // Reconcile provisional rows whose engine write already landed (entity != 0) or whose owning frame on the same
    // thread has already unwound (current_rsp >= borrow_rsp, since x64 stacks grow downward).
    void reconcile_provisional(uintptr_t current_rsp, uint32_t current_tid) noexcept {
        if (!any_provisional()) return;
        for (uint32_t i = 0; i < kBank; ++i) {
            if (!provisional_test(i)) continue;
            if (bank[i].occupied()) {
                provisional_clear(i);
            } else if (current_tid != 0 && borrow_tid[i] == current_tid && current_rsp >= borrow_rsp[i]) {
                provisional_clear(i);
            }
        }
    }

    void reset_for_owner(uint64_t epoch, uintptr_t w, uint32_t e, uint32_t h, uint64_t account, uintptr_t c) noexcept {
        in_use = true;
        world_epoch = epoch;
        world = w;
        entity = e;
        handle = h;
        account_id = account;
        container = c;
        binding_stale = false;
        bank_active = false;
        hwm = 0;
        in_bank_loop = false;
        bank_loop_end = 0;
        provisional_clear_all();
        capture_busy = false;
        capture_rsp = 0;
        capture_tid = 0;
        window_saturated = false;
        saved_over_reported = false;
        client_keys_over16_warned = false;
        last_full_sig = 0;
        bank.fill(BuffRow{});
        capture_scratch.fill(BuffRow{});
    }

    void retire() noexcept {
        in_use = false;
        world_epoch = 0;
        world = 0;
        entity = 0;
        handle = 0;
        account_id = 0;
        container = 0;
        binding_stale = false;
        bank_active = false;
        hwm = 0;
        in_bank_loop = false;
        bank_loop_end = 0;
        provisional_clear_all();
        capture_busy = false;
        capture_rsp = 0;
        capture_tid = 0;
        window_saturated = false;
        saved_over_reported = false;
        client_keys_over16_warned = false;
        last_full_sig = 0;
        bank.fill(BuffRow{});
        capture_scratch.fill(BuffRow{});
    }
};

// Whole buff-slots manager. Preallocates all `kMaxOwners` OwnerSlots once on construction (no reallocation while live).
class Manager {
   public:
    explicit Manager(const Layout& layout, span_arena::MemoryOps mem = default_memory_ops())
        : l_(layout), mem_(mem), slots_(std::make_unique<OwnerSlot[]>(kMaxOwners)) {}
    Manager(const Manager&) = delete;
    Manager& operator=(const Manager&) = delete;

    const Layout& layout() const noexcept { return l_; }
    RefusalRing& refusals() noexcept { return refusals_; }
    const RefusalRing& refusals() const noexcept { return refusals_; }

    uint64_t take_client_key_warnings() noexcept {
        return client_key_warnings_.exchange(0, std::memory_order_relaxed);
    }

    // ---- activation & policy ---------------------------------------------------------------------------------------
    void set_active(bool on, uint32_t inactive_reason = KILN_BUFF_ROOM_REASON_NONE) noexcept {
        inactive_reason_.store(on ? static_cast<uint32_t>(KILN_BUFF_ROOM_REASON_NONE) : inactive_reason,
                               std::memory_order_release);
        active_.store(on, std::memory_order_release);
    }
    bool active() const noexcept {
        if (!active_.load(std::memory_order_acquire)) return false;
        const auto pol = policy();
        return pol && pol->valid;
    }
    uint32_t effective_reason(bool has_server_world) const noexcept {
        if (!has_server_world) return KILN_BUFF_ROOM_REASON_WORLD;
        if (!active_.load(std::memory_order_acquire)) {
            const uint32_t r = inactive_reason_.load(std::memory_order_acquire);
            return r != KILN_BUFF_ROOM_REASON_NONE ? r : static_cast<uint32_t>(KILN_BUFF_ROOM_REASON_NOT_READY);
        }
        const auto pol = policy();
        if (!pol) return KILN_BUFF_ROOM_REASON_NOT_READY;
        if (!pol->valid) return KILN_BUFF_ROOM_REASON_DATA;
        return KILN_BUFF_ROOM_REASON_NONE;
    }

    void set_policy(std::shared_ptr<const PolicySnapshot> snap) {
        // At Pre, keep the last good placement policy until a retry succeeds. Switching
        // readers and cleanup to stock here would strand already running bank entities.
        if (!snap || !snap->valid) {
            for (uint32_t i = 0; i < kMaxOwners; ++i) {
                std::lock_guard lock(slots_[i].op_mu);
                if (slots_[i].in_use && slots_[i].bank_active) return;
            }
        }
        std::lock_guard lock(pol_mu_);
        policy_ = std::move(snap);
    }
    std::shared_ptr<const PolicySnapshot> policy() const {
        std::lock_guard lock(pol_mu_);
        return policy_;
    }

    // ---- world & player lifecycle (Pre/Post/world events) ----------------------------------------------------------
    void begin_world(uintptr_t world, uintptr_t storage) {
        std::lock_guard dlock(dir_mu_);
        ++world_epoch_;
        records_ = record_stride_ = record_count_ = 0;
        refusals_.clear();
        client_key_warnings_.store(0, std::memory_order_relaxed);
        world_ = world;
        storage_ = storage;
        step_.store(0, std::memory_order_release);
        for (uint32_t i = 0; i < kMaxOwners; ++i) {
            std::lock_guard olock(slots_[i].op_mu);
            slots_[i].retire();
        }
    }

    void end_world() {
        std::lock_guard dlock(dir_mu_);
        ++world_epoch_;
        records_ = record_stride_ = record_count_ = 0;
        refusals_.clear();
        client_key_warnings_.store(0, std::memory_order_relaxed);
        world_ = 0;
        storage_ = 0;
        step_.store(0, std::memory_order_release);
        for (uint32_t i = 0; i < kMaxOwners; ++i) {
            std::lock_guard olock(slots_[i].op_mu);
            slots_[i].retire();
        }
    }

    void set_step(uint64_t step) noexcept { step_.store(step, std::memory_order_release); }
    uint64_t step() const noexcept { return step_.load(std::memory_order_acquire); }

    uintptr_t server_world() const noexcept {
        std::lock_guard lock(dir_mu_);
        return world_;
    }
    uintptr_t server_storage() const noexcept {
        std::lock_guard lock(dir_mu_);
        return storage_;
    }
    uint64_t world_epoch() const noexcept {
        std::lock_guard lock(dir_mu_);
        return world_epoch_;
    }

    // Verify a storage pointer from a game job belongs to our active server world and has kind == 0.
    bool is_server_storage(uintptr_t storage) const noexcept {
        if (!storage) return false;
        uintptr_t expected = 0;
        {
            std::lock_guard lock(dir_mu_);
            expected = storage_;
        }
        if (!expected || storage != expected) return false;
        uint8_t kind = 0xFFu;
        return mem_.read(storage + static_cast<uintptr_t>(l_.storage_kind), &kind, 1, mem_.user) && kind == 0u;
    }

    void set_player_records(uintptr_t base, size_t stride, uint32_t count) {
        std::lock_guard lock(dir_mu_);
        records_ = base;
        record_stride_ = stride;
        record_count_ = count;
    }

    // Reconcile live players at quiescent Pre (no sim jobs running):
    //  - Retires any owner who left or whose incarnation (handle, account_id) changed (never reuses a bank by slot!).
    //  - Refreshes the reverse container map for every live player, clearing stale bindings.
    //  - Clears any leftover provisional / capture_busy flags at the safe barrier.
    void sync_players(uintptr_t world, const PlayerRecord* players, size_t count) {
        std::lock_guard dlock(dir_mu_);
        if (!world || world != world_) return;

        // Track which entities remain alive with the same incarnation.
        for (uint32_t i = 0; i < kMaxOwners; ++i) {
            OwnerSlot& s = slots_[i];
            std::lock_guard olock(s.op_mu);
            if (!s.in_use) continue;
            const PlayerRecord* match = nullptr;
            for (size_t k = 0; k < count; ++k) {
                if (players[k].entity == s.entity) {
                    match = &players[k];
                    break;
                }
            }
            if (!match) {
                // Player genuinely gone -> retire bank.
                s.retire();
                continue;
            }
            // Incarnation check: if handle was known (or now becomes known and differs) or account_id changed,
            // this is a NEW player reusing the same entity ID -> retire old bank and start fresh!
            const bool had_inc = (s.handle != 0 || s.account_id != 0);
            const bool new_inc = (match->handle != 0 || match->account_id != 0);
            if (had_inc && new_inc && (s.handle != match->handle ||
                (s.account_id && match->account_id && s.account_id != match->account_id))) {
                s.reset_for_owner(world_epoch_, world_, match->entity, match->handle, match->account_id, match->container);
                continue;
            }
            if (new_inc && (!had_inc || !s.account_id)) {
                s.handle = match->handle;
                s.account_id = match->account_id;
            }
            s.container = match->container;
            s.binding_stale = (match->container == 0);
            s.provisional_clear_all();
            s.capture_busy = false;
            s.capture_rsp = 0;
            s.capture_tid = 0;
            s.in_bank_loop = false;
            s.bank_loop_end = 0;
        }

        // Bind any newly arrived live players.
        for (size_t k = 0; k < count; ++k) {
            const PlayerRecord& pr = players[k];
            if (!is_player_entity(pr.entity)) continue;
            if (find_slot_locked(pr.entity)) continue;
            OwnerSlot* free_slot = alloc_slot_locked();
            if (!free_slot) break;
            std::lock_guard olock(free_slot->op_mu);
            free_slot->reset_for_owner(world_epoch_, world_, pr.entity, pr.handle, pr.account_id, pr.container);
            free_slot->binding_stale = (pr.container == 0);
        }
    }

    // Mark an owner's binding stale if its component pointer moved or failed verification.
    void mark_binding_stale(uint32_t entity) {
        std::lock_guard dlock(dir_mu_);
        if (OwnerSlot* s = find_slot_locked(entity)) {
            std::lock_guard olock(s->op_mu);
            s->container = 0;
            s->binding_stale = true;
        }
    }

    // Bind or refresh a player's container pointer on authorized apply or cleanup (handles fresh join before next Pre,
    // or ECS chunk movement within a step). Returns nullptr if entity is not a player or no slot is available.
    OwnerSlot* bind_on_job(uintptr_t storage, uint32_t entity, uintptr_t container) {
        if (!is_player_entity(entity) || !container || !is_server_storage(storage)) return nullptr;
        std::lock_guard dlock(dir_mu_);
        if (!world_ || storage != storage_) return nullptr;
        // The live connection may have changed since Pre, including reuse at the same ECS address.
        uint32_t handle = 0;
        if (record_stride_ && !read_handle_locked(entity, &handle)) return nullptr;
        // Clear any stale reverse entry claiming this same container address for another entity.
        for (uint32_t i = 0; i < kMaxOwners; ++i) {
            if (slots_[i].in_use && slots_[i].entity != entity && slots_[i].container == container) {
                std::lock_guard olock(slots_[i].op_mu);
                slots_[i].container = 0;
                slots_[i].binding_stale = true;
            }
        }
        OwnerSlot* s = find_slot_locked(entity);
        if (!s) {
            s = alloc_slot_locked();
            if (!s) return nullptr;
            std::lock_guard olock(s->op_mu);
            s->reset_for_owner(world_epoch_, world_, entity, handle, 0, container);
            return s;
        }
        std::lock_guard olock(s->op_mu);
        if (record_stride_ && s->handle != handle)
            s->reset_for_owner(world_epoch_, world_, entity, handle, 0, container);
        s->container = container;
        s->binding_stale = false;
        return s;
    }

    // Resolve component-only callers (Remove, AppliedBuffEvent, Lock, interaction_attempt, CanUseBuff) via reverse map.
    OwnerSlot* find_by_container(uintptr_t container) const {
        if (!container) return nullptr;
        std::lock_guard dlock(dir_mu_);
        if (!world_) return nullptr;
        for (uint32_t i = 0; i < kMaxOwners; ++i) {
            if (slots_[i].in_use && slots_[i].container == container)
                return current_locked(slots_[i]) ? &slots_[i] : nullptr;
        }
        return nullptr;
    }

    OwnerSlot* find_by_entity(uint32_t entity) const {
        if (!is_player_entity(entity)) return nullptr;
        std::lock_guard dlock(dir_mu_);
        if (!world_) return nullptr;
        auto* s = find_slot_locked(entity);
        return s && current_locked(*s) ? s : nullptr;
    }

    static bool is_player_entity(uint32_t e) noexcept { return e >= 1u && e <= kMaxPlayerEntity; }

    // ---- Hook 1 & 2: FindSlot pre-CALL mid (ApplyBuffCore & CanUseBuff) -------------------------------------------
    // `container`: BuffContainer*; `buff_type_ptr`: const BuffType*; `has_forced`, `forced_old_type`: OptionalOld;
    // `read_only`: true for CanUseBuff, false for ApplyBuffCore;
    // `target_entity`: known in ApplyBuffCore (R14D), 0 in CanUseBuff (resolved via container reverse map);
    // `item_id`: known item id if called from an item action check, else 0.
    LookupOutcome on_find_slot(uintptr_t storage, uint32_t target_entity, uintptr_t container, uintptr_t buff_type_ptr,
                               bool has_forced, uint32_t forced_old_type, bool read_only, uintptr_t caller_rsp,
                               uint32_t caller_tid, uint32_t item_id = 0, bool log_refusal = true) {
        LookupOutcome out{};
        if (!container || !buff_type_ptr || !is_server_storage(storage)) return out;

        uint32_t type_id = 0;
        uint8_t slot_group = 0xFFu;
        if (!mem_.read(buff_type_ptr + static_cast<uintptr_t>(l_.bt_id_off), &type_id, sizeof type_id, mem_.user) ||
            !mem_.read(buff_type_ptr + static_cast<uintptr_t>(l_.bt_slot_off), &slot_group, 1, mem_.user)) {
            return out;
        }
        if (slot_group != static_cast<uint8_t>(l_.group_buff)) return out;
        if (has_forced ? (forced_old_type == 0) : (type_id == 0)) return out;

        OwnerSlot* owner = target_entity ? bind_on_job(storage, target_entity, container) : find_by_container(container);
        if (!owner) return out;

        const bool is_active = active();
        auto* window = reinterpret_cast<BuffRow*>(container + static_cast<uintptr_t>(l_.buffs_off));

        std::lock_guard olock(owner->op_mu);
        if (!owner->in_use) return out;
        if (!read_only) owner->reconcile_provisional(caller_rsp, caller_tid);

        // Read the 16 physical Buff rows.
        std::array<BuffRow, kWindow> phys{};
        if (!mem_.read(reinterpret_cast<uintptr_t>(window), phys.data(), sizeof phys, mem_.user)) return out;

        // If inactive, NEVER alter execution (pure fallthrough).
        // When explicitly switched off via config on a verified build (REASON_CONFIG), still diagnose stock-16 refusals.
        if (!is_active) {
            if (!has_forced && log_refusal &&
                inactive_reason_.load(std::memory_order_acquire) == KILN_BUFF_ROOM_REASON_CONFIG) {
                bool matched = false;
                bool has_free = false;
                for (uint32_t i = 0; i < kWindow; ++i) {
                    if (phys[i].type == type_id) {
                        matched = true;
                        break;
                    }
                    if (!phys[i].occupied()) has_free = true;
                }
                if (!matched && !has_free) {
                    out.refused_full = true;
                    record_full_refusal_locked(*owner, item_id, type_id);
                }
            }
            return out;  // Fallthrough: stock FindSlot runs unchanged
        }

        // Forced replacement search: match ONLY `forced_old_type` across window then bank, never fall back to a free row.
        if (has_forced) {
            for (uint32_t i = 0; i < kWindow; ++i) {
                if (phys[i].type == forced_old_type) {
                    // Stock FindSlot finds the exact same window row.
                    return out;
                }
            }
            if (!owner->bank_active || owner->hwm == 0) return out;  // stock returns miss
            for (uint32_t j = 0; j < owner->hwm; ++j) {
                if (owner->bank[j].type == forced_old_type) {
                    out.action = LookupAction::Handled;
                    out.result = {kFindSlotOk, {}, 0u, &owner->bank[j]};
                    return out;
                }
            }
            // Forced miss across both stores.
            out.action = LookupAction::Handled;
            out.result = {kFindSlotMiss, {}, 0u, nullptr};
            return out;
        }

        // Ordinary search:
        //  1. Match physical window first (matching pending-cleanse and entity==0 rows identically to stock).
        int32_t last_phys_free = -1;
        for (uint32_t i = 0; i < kWindow; ++i) {
            if (phys[i].type == type_id) {
                // Physical match: stock FindSlot returns this exact row.
                return out;
            }
            if (!phys[i].occupied()) last_phys_free = static_cast<int32_t>(i);
        }

        //  2. Match bank before taking any free physical hole (even if a physical hole opened before cleanup!).
        if (owner->bank_active && owner->hwm > 0) {
            for (uint32_t j = 0; j < owner->hwm; ++j) {
                if (owner->bank[j].type == type_id) {
                    out.action = LookupAction::Handled;
                    out.result = {kFindSlotOk, {}, 0u, &owner->bank[j]};
                    return out;
                }
            }
        }

        //  3. No match in either store -> genuinely new BuffType.
        //     Prefer a free physical slot via stock FindSlot (zero overhead fast path).
        if (last_phys_free >= 0) return out;

        //  4. Physical window is completely full (16 occupied). Spill / allocate in bank!
        //     If binding went stale during play, block new bank writes until recovery at the safe barrier.
        if (owner->binding_stale) {
            out.action = LookupAction::Handled;
            out.result = {kFindSlotMiss, {}, 0u, nullptr};
            return out;
        }

        // Find last free non-provisional bank row within active prefix, or append up to kBank.
        int32_t pick = -1;
        if (owner->bank_active) {
            for (uint32_t j = 0; j < owner->hwm; ++j) {
                if (!owner->bank[j].occupied() && !owner->provisional_test(j)) pick = static_cast<int32_t>(j);
            }
            if (pick < 0 && owner->hwm < kBank) pick = static_cast<int32_t>(owner->hwm);
        } else {
            pick = 0;
        }

        if (pick < 0) {
            // All 128 rows (16 window + 112 bank) are occupied or provisionally borrowed -> genuine 128/128 refusal!
            out.action = LookupAction::Handled;
            out.result = {kFindSlotMiss, {}, 0u, nullptr};
            out.refused_full = true;
            if (log_refusal) record_full_refusal_locked(*owner, item_id, type_id);
            return out;
        }

        if (read_only) {
            // CanUseBuff: NEVER activate bank, mutate hwm or reserve storage on a speculative read!
            out.action = LookupAction::Handled;
            out.result = {kFindSlotOk, {}, 0u, const_cast<BuffRow*>(&kImmutableEmptyRow)};
            return out;
        }

        // Actual write (ApplyBuffCore): activate bank if first overflow, hand pinned writable slot, mark provisional.
        const uint32_t idx = static_cast<uint32_t>(pick);
        owner->bank_active = true;
        if (idx >= owner->hwm) owner->hwm = idx + 1u;
        owner->bank[idx].state = 0;  // ensure no stale cleansed flag on a free slot
        owner->provisional_set(idx, caller_rsp, caller_tid);
        out.action = LookupAction::Handled;
        out.result = {kFindSlotOk, {}, 0u, &owner->bank[idx]};
        return out;
    }

    // ---- Hook 3: Remove entry detour -------------------------------------------------------------------------------
    // Call `physical_buff_has_type` BEFORE calling original Remove, then `on_remove_after` AFTER original Remove.
    bool physical_buff_has_type(uintptr_t container, uint32_t type_id) const {
        if (!container || !type_id) return false;
        std::array<BuffRow, kWindow> phys{};
        if (!mem_.read(container + static_cast<uintptr_t>(l_.buffs_off), phys.data(), sizeof phys, mem_.user))
            return false;
        for (const BuffRow& r : phys)
            if (r.type == type_id) return true;
        return false;
    }

    // Marks +8 on first matching bank row if physical Buff did not match. Returns true if a bank row was marked.
    bool on_remove_after(uintptr_t container, uint32_t type_id, bool physical_buff_matched) {
        if (!active() || !container || !type_id || physical_buff_matched) return false;
        OwnerSlot* owner = find_by_container(container);
        if (!owner) return false;
        std::lock_guard olock(owner->op_mu);
        if (!owner->in_use || !owner->bank_active || owner->hwm == 0) return false;
        for (uint32_t j = 0; j < owner->hwm; ++j) {
            if (owner->bank[j].type == type_id) {
                owner->bank[j].set_cleansed();
                return true;
            }
        }
        return false;
    }

    // ---- Hook 4: update_buffcontainer mid (loop exit 1 & exit 2 + placement) --------------------------------------
    CleanupOutcome on_cleanup_exit(uintptr_t storage, uint32_t entity, uintptr_t container, uintptr_t rsi) {
        CleanupOutcome out{};
        if (!active() || !container || !is_server_storage(storage)) return out;

        const uintptr_t phys_end = container + static_cast<uintptr_t>(l_.buffs_off) + static_cast<uintptr_t>(l_.window_bytes);
        OwnerSlot* owner = (rsi == phys_end) ? bind_on_job(storage, entity, container) : find_by_container(container);
        if (!owner) return out;

        const auto pol = policy();
        if (!pol || !pol->valid) return out;

        std::lock_guard olock(owner->op_mu);
        if (!owner->in_use) return out;

        // First exit: RSI == container + 0xf0.
        if (rsi == phys_end) {
            // Reconcile any provisional bits left from earlier steps/applies (no ApplyBuffCore is active here).
            owner->provisional_clear_all();
            if (owner->bank_active && owner->hwm > 0) {
                // Jump back to loop body over our frozen bank prefix [0 .. hwm).
                owner->in_bank_loop = true;
                owner->bank_loop_end = reinterpret_cast<uintptr_t>(owner->bank.data() + owner->hwm);
                out.jump_to_bank = true;
                out.bank_ptr = owner->bank.data();
                out.bank_count = owner->hwm;
                return out;
            }
            // Empty bank (or no bank yet): run placement right now (Correction #1: start spilling at 16!).
            place_locked(*owner, container, *pol, &out);
            return out;
        }

        // Second exit: recognize the bank end; NEVER re-enter the bank loop.
        if (owner->in_bank_loop && rsi == owner->bank_loop_end) {
            owner->in_bank_loop = false;
            owner->bank_loop_end = 0;
            // All nested 5e590 -> ApplyBuffCore calls inside the bank loop have returned.
            owner->provisional_clear_all();
            place_locked(*owner, container, *pol, &out);
            return out;
        }
        return out;
    }

    // ---- Hook 5: AppliedBuffEvent builder count seed ---------------------------------------------------------------
    uint32_t count_bank_nonzero_types(uintptr_t container) const {
        if (!active() || !container) return 0;
        OwnerSlot* owner = find_by_container(container);
        if (!owner) return 0;
        std::lock_guard olock(owner->op_mu);
        if (!owner->in_use || !owner->bank_active || owner->hwm == 0) return 0;
        uint32_t n = 0;
        for (uint32_t j = 0; j < owner->hwm; ++j)
            if (owner->bank[j].has_type()) ++n;
        return n;
    }

    // ---- Hooks 6, 7, 8: hasBuff VM, Lock, interaction_attempt (raw bank type match, pending-cleanse included) ------
    bool bank_has_type_raw(uintptr_t container, uint32_t type_id) const {
        if (!active() || !container || !type_id) return false;
        OwnerSlot* owner = find_by_container(container);
        if (!owner) return false;
        std::lock_guard olock(owner->op_mu);
        if (!owner->in_use || !owner->bank_active || owner->hwm == 0) return false;
        for (uint32_t j = 0; j < owner->hwm; ++j)
            if (owner->bank[j].type == type_id) return true;
        return false;
    }

    // Variant for hasBuff where storage and target entity are directly available (recovers even if container moved).
    bool bank_has_type_raw_for_entity(uintptr_t storage, uint32_t entity, uintptr_t container, uint32_t type_id) const {
        if (!active() || !container || !type_id || !is_server_storage(storage)) return false;
        OwnerSlot* owner = is_player_entity(entity) ? find_by_entity(entity) : find_by_container(container);
        if (!owner) return false;
        std::lock_guard olock(owner->op_mu);
        if (!owner->in_use || !owner->bank_active || owner->hwm == 0) return false;
        for (uint32_t j = 0; j < owner->hwm; ++j)
            if (owner->bank[j].type == type_id) return true;
        return false;
    }

    // ---- Hook 9: characters/Capture mid (select up to 16 saveable rows into preallocated per-owner scratch) --------
    CaptureOutcome on_capture_buffs(uintptr_t world, uint32_t entity, uintptr_t real_container, uintptr_t r13,
                                    uintptr_t registry, uint8_t food_status, uintptr_t caller_rsp, uint32_t caller_tid,
                                    uintptr_t entity_ref) {
        CaptureOutcome out{};
        if (!active_.load(std::memory_order_acquire) || food_status != 0 || !real_container || !registry) return out;
        const auto pol = policy();
        if (!pol || !pol->valid) return out;
        if (r13 != real_container + static_cast<uintptr_t>(l_.buffs_off)) return out;
        {
            std::lock_guard dlock(dir_mu_);
            if (!world_ || world != world_) return out;
        }
        OwnerSlot* owner = find_by_entity(entity);
        if (!owner) return out;

        std::lock_guard olock(owner->op_mu);
        if (!owner->in_use || !owner->bank_active || owner->hwm == 0) return out;

        // Protect per-owner scratch against nested capture.
        if (owner->capture_busy) {
            const bool unwound = (caller_tid != 0 && owner->capture_tid == caller_tid && caller_rsp >= owner->capture_rsp);
            if (!unwound) {
                out.nested_fault = true;
                return out;
            }
            owner->capture_busy = false;
        }

        std::array<BuffRow, kWindow> scratch{};
        if (!mem_.read(r13, scratch.data(), sizeof scratch, mem_.user)) {
            out.registry_fault = true;
            return out;
        }

        auto eligible = [&](const BuffRow& r, bool* err) -> bool {
            if (!r.occupied() || r.cleansed()) return false;
            return capture_type_is_saved(registry, r.type, l_, mem_, err);
        };

        SavedOrder order{*pol};
        std::array<bool, kWindow> keep{};
        uint32_t eligible_count = 0;
        for (uint32_t i = 0; i < kWindow; ++i) {
            bool rerr = false;
            if (eligible(scratch[i], &rerr)) {
                keep[i] = true;
                order.select(i, scratch[i].type);
                ++eligible_count;
            }
            if (rerr) {
                out.registry_fault = true;
                return out;
            }
        }

        uint32_t fill_cursor = 0;
        uint32_t placed_from_bank = 0;
        uint32_t saved_over = 0;

        for (uint32_t j = 0; j < owner->hwm; ++j) {
            bool rerr = false;
            const bool ok = eligible(owner->bank[j], &rerr);
            if (rerr) {
                out.registry_fault = true;
                return out;
            }
            if (!ok) continue;
            ++eligible_count;
            while (fill_cursor < kWindow && keep[fill_cursor]) ++fill_cursor;
            if (fill_cursor == kWindow) ++saved_over;
            const auto dest = order.select(fill_cursor, owner->bank[j].type);
            if (dest < kWindow) {
                scratch[dest] = owner->bank[j];
                keep[dest] = true;
                ++placed_from_bank;
            }
        }

        const auto first_omitted = order.first_omitted;
        out.saved_total = eligible_count;
        out.saved_over = saved_over;
        out.first_omitted_saved = first_omitted;

        if (saved_over > 0 && !owner->saved_over_reported) {
            owner->saved_over_reported = true;
            refusals_.push({step(), entity, 0u, first_omitted, KILN_BUFF_ROOM_REFUSED_SAVED});
        }

        if (placed_from_bank == 0) return out;  // stock physical rows already hold all <= 16 eligible buffs

        owner->capture_scratch = scratch;
        owner->capture_busy = true;
        owner->capture_ref = entity_ref;
        owner->capture_rsp = caller_rsp;
        owner->capture_tid = caller_tid;
        out.redirect = true;
        out.scratch_ptr = owner->capture_scratch.data();
        return out;
    }

    // Release capture scratch lock on Capture After (optional; also auto-reconciled by stack unwind & Pre sync).
    void on_capture_after(uintptr_t world, uint32_t entity, uintptr_t entity_ref) {
        {
            std::lock_guard dlock(dir_mu_);
            if (!world_ || world != world_) return;
        }
        OwnerSlot* owner = find_by_entity(entity);
        if (!owner) return;
        std::lock_guard olock(owner->op_mu);
        // After also fires for nested captures which never borrowed scratch.
        if (!owner->capture_busy || owner->capture_ref != entity_ref) return;
        owner->capture_busy = false;
        owner->capture_rsp = 0;
        owner->capture_tid = 0;
    }

    // ---- kiln.internal.buff_room v1 service methods ----------------------------------------------------------------
    KilnResult service_rows(uint32_t player, bool player_exists, KilnBuffRoomRow* out, uint32_t cap,
                            uint32_t* count) const {
        if (!count || (cap > 0 && !out)) return KILN_ERR_INVALID_ARGUMENT;
        *count = 0;
        if (!active()) return KILN_ERR_UNAVAILABLE;
        if (!player_exists) return KILN_ERR_NOT_FOUND;
        OwnerSlot* owner = find_by_entity(player);
        if (!owner) return KILN_OK;  // live player with no bank yet: 0 bank rows

        std::lock_guard olock(owner->op_mu);
        if (!owner->in_use) return KILN_OK;
        uint32_t total = 0;
        if (owner->bank_active) {
            for (uint32_t j = 0; j < owner->hwm; ++j) {
                const BuffRow& r = owner->bank[j];
                if (!r.occupied() && !r.has_type()) continue;
                if (total < cap) {
                    out[total] = {r.entity, r.type, r.state, kWindow + j};
                }
                ++total;
            }
        }
        *count = total;
        return KILN_OK;
    }

    KilnResult service_budget(uint32_t player, uintptr_t container, bool has_server_world, bool player_exists,
                              KilnBuffRoomBudget* out) const {
        if (!out || out->size < sizeof(KilnBuffRoomBudget)) return KILN_ERR_INVALID_ARGUMENT;
        const uint32_t caller_size = out->size;
        std::memset(out, 0, sizeof(KilnBuffRoomBudget));
        out->size = caller_size;

        if (!has_server_world) {
            out->active = 0;
            out->reason = KILN_BUFF_ROOM_REASON_WORLD;
            out->capacity = kWindow;
            return KILN_OK;
        }
        if (!player_exists) return KILN_ERR_NOT_FOUND;

        const uint32_t reason = effective_reason(true);
        const bool is_active = (reason == KILN_BUFF_ROOM_REASON_NONE);
        out->active = is_active ? 1u : 0u;
        out->reason = reason;
        out->capacity = is_active ? kCapacity : kWindow;

        const auto pol = policy();
        uint32_t win_used = 0, bank_used = 0, saved = 0;

        if (container) {
            std::array<BuffRow, kWindow> phys{};
            if (mem_.read(container + static_cast<uintptr_t>(l_.buffs_off), phys.data(), sizeof phys, mem_.user)) {
                for (const BuffRow& r : phys) {
                    if (!r.occupied()) continue;
                    ++win_used;
                    if (!r.cleansed() && pol && pol->meta_of(r.type).is_saved) ++saved;
                }
            }
        }

        if (is_active) {
            if (OwnerSlot* owner = find_by_entity(player)) {
                std::lock_guard olock(owner->op_mu);
                if (owner->in_use && owner->bank_active) {
                    for (uint32_t j = 0; j < owner->hwm; ++j) {
                        const BuffRow& r = owner->bank[j];
                        if (!r.occupied()) continue;
                        ++bank_used;
                        if (!r.cleansed() && pol && pol->meta_of(r.type).is_saved) ++saved;
                    }
                }
            }
        }

        out->window_used = win_used;
        out->bank_used = bank_used;
        out->used = win_used + bank_used;
        out->saved = saved;
        out->saved_over = saved > kSavedLimit ? saved - kSavedLimit : 0u;
        return KILN_OK;
    }

    int32_t service_contains(uint32_t player, uint32_t type) const {
        if (!active() || !type) return 0;
        OwnerSlot* owner = find_by_entity(player);
        if (!owner) return 0;
        std::lock_guard olock(owner->op_mu);
        if (!owner->in_use || !owner->bank_active) return 0;
        for (uint32_t j = 0; j < owner->hwm; ++j) {
            const BuffRow& r = owner->bank[j];
            if (r.occupied() && !r.cleansed() && r.type == type) return 1;
        }
        return 0;
    }

    KilnResult service_take_refusals(KilnBuffRoomRefusal* out, uint32_t cap, uint32_t* count) {
        return refusals_.take(out, cap, count);
    }

    const span_arena::MemoryOps& mem() const noexcept { return mem_; }

   private:
    // ServerPlayers is fixed for the world. Unlike the cached player list, its handle includes
    // the generation of the current connection even before the next Pre. Jobs only read it.
    bool read_handle_locked(uint32_t entity, uint32_t* handle) const {
        return records_ && entity && entity <= record_count_ &&
               mem_.read(records_ + (entity - 1) * record_stride_, handle, sizeof *handle, mem_.user) && *handle;
    }

    bool current_locked(const OwnerSlot& s) const {
        uint32_t handle = 0;
        return !record_stride_ || (read_handle_locked(s.entity, &handle) && s.handle == handle);
    }

    OwnerSlot* find_slot_locked(uint32_t entity) const noexcept {
        for (uint32_t i = 0; i < kMaxOwners; ++i) {
            if (slots_[i].in_use && slots_[i].entity == entity) return &slots_[i];
        }
        return nullptr;
    }

    OwnerSlot* alloc_slot_locked() noexcept {
        for (uint32_t i = 0; i < kMaxOwners; ++i) {
            if (!slots_[i].in_use) return &slots_[i];
        }
        return nullptr;
    }

    // Coalesce preflight and apply on the same step. The consumer enforces the
    // minute limit using a monotonic clock, independent of the simulation rate.
    void record_full_refusal_locked(OwnerSlot& owner, uint32_t item, uint32_t type) {
        const uint64_t sig = item ? uint64_t{item} << 32 : type;
        const auto now = step();
        if (owner.last_full_sig == sig && owner.last_full_step == now) return;
        owner.last_full_sig = sig;
        owner.last_full_step = now;
        refusals_.push({now, owner.entity, item, type, KILN_BUFF_ROOM_REFUSED_FULL});
    }

    // Window placement ("Select, do not physically sort"):
    //  - Aims at W = min(U, 16, max(15, P, U - 112)) physical occupants.
    //  - Keeps winning window incumbents at their exact original indices.
    //  - Never moves rows with cleansed != 0 or dead type-only residue; never runs while provisional rows exist.
    void place_locked(OwnerSlot& owner, uintptr_t container, const PolicySnapshot& pol, CleanupOutcome* out) {
        if (owner.any_provisional()) return;  // defer while borrowed

        const uintptr_t win_addr = container + static_cast<uintptr_t>(l_.buffs_off);
        std::array<BuffRow, kWindow> win{};
        if (!mem_.read(win_addr, win.data(), sizeof win, mem_.user)) return;

        struct Item {
            uint32_t index = 0;  // 0..15 window, 16..127 bank
            bool in_window = false;
            bool cleansed = false;
            BuffMeta meta{};
            bool winner = false;
        };

        std::array<Item, kCapacity> items{};
        uint32_t item_n = 0;
        int32_t U = 0;
        int32_t P = 0;
        int32_t client_keys = 0;
        uint32_t win_forced_winners = 0;
        uint32_t win_unmovable_nonocc = 0;
        uint32_t bank_occupied = 0;
        uint32_t bank_unmovable_slots = 0;
        uint32_t saved_total = 0;

        for (uint32_t i = 0; i < kWindow; ++i) {
            if (!win[i].occupied()) {
                if (!win[i].truly_empty()) ++win_unmovable_nonocc;
                continue;
            }
            const BuffMeta m = pol.meta_of(win[i].type);
            Item it{i, true, win[i].cleansed(), m, false};
            if (it.cleansed) {
                it.winner = true;
                ++win_forced_winners;
            }
            items[item_n++] = it;
            ++U;
            if (m.is_protected()) ++P;
            if (m.client_sensitive()) ++client_keys;
            if (!it.cleansed && m.is_saved) ++saved_total;
        }

        if (owner.bank_active) {
            for (uint32_t j = 0; j < owner.hwm; ++j) {
                if (!owner.bank[j].occupied()) {
                    if (!owner.bank[j].truly_empty()) ++bank_unmovable_slots;
                    continue;
                }
                const BuffMeta m = pol.meta_of(owner.bank[j].type);
                Item it{kWindow + j, false, owner.bank[j].cleansed(), m, false};
                if (it.cleansed) ++bank_unmovable_slots;
                items[item_n++] = it;
                ++U;
                ++bank_occupied;
                if (m.is_protected()) ++P;
                if (m.client_sensitive()) ++client_keys;
                if (!it.cleansed && m.is_saved) ++saved_total;
            }
        }

        // Fast path: under 16 and bank empty -> just shrink hwm and finish.
        if (U < static_cast<int32_t>(kWindow) && bank_occupied == 0) {
            shrink_hwm_locked(owner);
            owner.window_saturated = false;
            return;
        }

        // Target physical occupancy (signed arithmetic as in DESIGN.md).
        int32_t W = std::min<int32_t>(U, std::min<int32_t>(static_cast<int32_t>(kWindow),
                                                           std::max<int32_t>({15, P, U - static_cast<int32_t>(kBank)})));
        // Respect any unmovable non-occupied residue in window or bank.
        const int32_t max_win = static_cast<int32_t>(kWindow) - static_cast<int32_t>(win_unmovable_nonocc);
        const int32_t min_win = std::max<int32_t>(static_cast<int32_t>(win_forced_winners),
                                                  U - (static_cast<int32_t>(kBank) - static_cast<int32_t>(bank_unmovable_slots)));
        W = std::clamp(W, min_win, std::max(min_win, max_win));

        // Sort movable items by deterministic priority key (smaller tuple = higher priority to stay in window):
        //   (priority_class, !is_saved, !display_relevant, hide_duration_in_ui, !in_window, index)
        std::array<uint32_t, kCapacity> movable{};
        uint32_t movable_n = 0;
        for (uint32_t i = 0; i < item_n; ++i) {
            if (!items[i].cleansed) movable[movable_n++] = i;
        }
        auto higher_priority = [&](uint32_t a_idx, uint32_t b_idx) {
            const Item& a = items[a_idx];
            const Item& b = items[b_idx];
            const uint8_t ca = a.meta.priority_class(), cb = b.meta.priority_class();
            if (ca != cb) return ca < cb;
            if (a.meta.is_saved != b.meta.is_saved) return a.meta.is_saved;
            const bool da = a.meta.display_relevant(), db = b.meta.display_relevant();
            if (da != db) return da;
            if (a.meta.hide_duration_in_ui != b.meta.hide_duration_in_ui) return !a.meta.hide_duration_in_ui;
            if (a.in_window != b.in_window) return a.in_window;
            return a.index < b.index;
        };
        std::sort(movable.begin(), movable.begin() + movable_n, higher_priority);

        const uint32_t need_winners = W > static_cast<int32_t>(win_forced_winners)
                                          ? static_cast<uint32_t>(W - static_cast<int32_t>(win_forced_winners))
                                          : 0u;
        for (uint32_t i = 0; i < movable_n && i < need_winners; ++i) {
            items[movable[i]].winner = true;
        }

        // Collect movers without sorting winners in place.
        std::array<uint32_t, kWindow> win_losers{};
        uint32_t win_losers_n = 0;
        std::array<uint32_t, kWindow> bank_winners{};
        uint32_t bank_winners_n = 0;
        std::array<uint32_t, kWindow> win_holes{};
        uint32_t win_holes_n = 0;

        for (uint32_t i = 0; i < kWindow; ++i) {
            if (win[i].truly_empty()) win_holes[win_holes_n++] = i;
        }
        for (uint32_t i = 0; i < item_n; ++i) {
            const Item& it = items[i];
            if (it.in_window && !it.winner) {
                win_losers[win_losers_n++] = it.index;
            } else if (!it.in_window && it.winner) {
                if (bank_winners_n < kWindow) bank_winners[bank_winners_n++] = it.index - kWindow;
            }
        }
        // Keep ascending order for deterministic moves.
        std::sort(win_losers.begin(), win_losers.begin() + win_losers_n);
        std::sort(bank_winners.begin(), bank_winners.begin() + bank_winners_n);

        bool dirty = false;
        uint32_t bw = 0, wh = 0, wl = 0;
        std::array<BuffRow, kBank> next_bank = owner.bank;
        bool next_bank_active = owner.bank_active;
        uint32_t next_hwm = owner.hwm;

        // Step A: fill empty window holes with winning bank rows.
        while (bw < bank_winners_n && wh < win_holes_n) {
            const uint32_t bi = bank_winners[bw++];
            const uint32_t wi = win_holes[wh++];
            win[wi] = next_bank[bi];
            next_bank[bi].clear();
            dirty = true;
        }

        // Step B: swap remaining bank winners with window losers in place.
        while (bw < bank_winners_n && wl < win_losers_n) {
            const uint32_t bi = bank_winners[bw++];
            const uint32_t wi = win_losers[wl++];
            std::swap(win[wi], next_bank[bi]);
            dirty = true;
        }

        // Step C: spill remaining window losers into free bank rows (activating the bank if needed at U == 16!).
        if (wl < win_losers_n && !owner.binding_stale) {
            uint32_t bi_scan = 0;
            while (wl < win_losers_n) {
                while (bi_scan < kBank && !next_bank[bi_scan].truly_empty()) ++bi_scan;
                if (bi_scan >= kBank) break;  // never drop an effect
                next_bank_active = true;
                const uint32_t wi = win_losers[wl++];
                next_bank[bi_scan] = win[wi];
                win[wi].clear();
                if (bi_scan + 1u > next_hwm) next_hwm = bi_scan + 1u;
                ++bi_scan;
                dirty = true;
            }
        }

        if (dirty) {
            // Write updated physical window back through guarded MemoryOps; only commit bank changes if the write landed.
            if (mem_.write(win_addr, win.data(), sizeof win, mem_.user)) {
                owner.bank = next_bank;
                owner.bank_active = next_bank_active;
                owner.hwm = next_hwm;
            } else {
                // Failed write: re-read physical window and keep bank untouched (zero row loss or duplication).
                dirty = false;
                mem_.read(win_addr, win.data(), sizeof win, mem_.user);
            }
        }

        shrink_hwm_locked(owner);

        // Compute post-placement diagnostics.
        uint32_t final_win_used = 0;
        for (const BuffRow& r : win)
            if (r.occupied()) ++final_win_used;

        out->dirty_window = dirty;
        out->client_keys_over16 = (client_keys > static_cast<int32_t>(kWindow));
        if (out->client_keys_over16 && !owner.client_keys_over16_warned && owner.entity && owner.entity <= 64) {
            // Player entities are slot + 1. Defer logging to Pre, including when the
            // window was already full of saved effects before the 17th key arrived.
            client_key_warnings_.fetch_or(uint64_t{1} << (owner.entity - 1), std::memory_order_relaxed);
            owner.client_keys_over16_warned = true;
        }

        const bool sat = (final_win_used == kWindow && U < static_cast<int32_t>(kCapacity));
        out->window_saturated = sat;
        if (sat && !owner.window_saturated) {
            owner.window_saturated = true;
            refusals_.push({step(), owner.entity, 0u, 0u, KILN_BUFF_ROOM_REFUSED_WINDOW});
        } else if (!sat) {
            owner.window_saturated = false;
        }

        if (saved_total > kSavedLimit) {
            out->saved_over = saved_total - kSavedLimit;
            SavedOrder order{pol};
            uint32_t seen_saved = 0;
            const auto count = [&](const BuffRow& r) {
                if (r.occupied() && !r.cleansed() && pol.meta_of(r.type).is_saved)
                    order.select(seen_saved++, r.type);
            };
            for (const BuffRow& r : win) count(r);
            if (owner.bank_active)
                for (uint32_t j = 0; j < owner.hwm && (!order.first_omitted || order.n); ++j) count(owner.bank[j]);
            const auto first_omitted = order.first_omitted;
            out->first_omitted_saved = first_omitted;
            if (!owner.saved_over_reported) {
                owner.saved_over_reported = true;
                refusals_.push({step(), owner.entity, 0u, first_omitted, KILN_BUFF_ROOM_REFUSED_SAVED});
            }
        }
    }

    static void shrink_hwm_locked(OwnerSlot& owner) noexcept {
        while (owner.hwm > 0 && owner.bank[owner.hwm - 1u].truly_empty()) --owner.hwm;
        if (owner.hwm == 0) owner.bank_active = false;
    }

    Layout l_;
    span_arena::MemoryOps mem_;
    std::unique_ptr<OwnerSlot[]> slots_;
    mutable std::mutex dir_mu_;  // protects world_, storage_, world_epoch_, slots_[i].in_use/entity/container
    uint64_t world_epoch_ = 0;
    uintptr_t world_ = 0;
    uintptr_t storage_ = 0;
    uintptr_t records_ = 0;
    size_t record_stride_ = 0;
    uint32_t record_count_ = 0;
    std::atomic<uint64_t> step_{0};
    std::atomic<bool> active_{false};
    std::atomic<uint32_t> inactive_reason_{KILN_BUFF_ROOM_REASON_NOT_READY};
    mutable std::mutex pol_mu_;
    std::shared_ptr<const PolicySnapshot> policy_;
    RefusalRing refusals_;
    std::atomic<uint64_t> client_key_warnings_{0};
};

// Resolved addresses and verified frame/struct offsets for the 9 mid-hook callbacks (portable & host-testable).
struct HookSites {
    uintptr_t apply_find_call = 0;
    uintptr_t canuse_find_call = 0;
    uintptr_t consume_ret = 0;
    uintptr_t canuse_ret_a = 0;
    uintptr_t canuse_ret_b = 0;
    uintptr_t remove_mid = 0;
    uintptr_t update_exit = 0;
    uintptr_t update_body = 0;
    uintptr_t applied_event = 0;
    uintptr_t has_mid = 0;
    uintptr_t has_hit = 0;
    uintptr_t lock_mid = 0;
    uintptr_t lock_hit = 0;
    uintptr_t attempt_mid = 0;
    uintptr_t attempt_hit = 0;
    uintptr_t capture_mid = 0;

    int64_t apply_ctx_off = -1;
    int64_t canuse_ret_off = -1;
    int64_t canuse_ctx_off = -1;
    int64_t update_cont_off = -1;
    int64_t update_ctx_off = -1;
    int64_t event_count_off = -1;
    int64_t has_vm_ctx_off = -1;
    int64_t capture_cont_off = -1;
    int64_t capture_status_off = -1;
    int64_t capture_reg_off = -1;

    bool valid_first_eight() const noexcept {
        return apply_find_call && canuse_find_call && canuse_ret_a && canuse_ret_b && remove_mid && update_exit &&
               update_body && applied_event && has_mid && has_hit && lock_mid && lock_hit && attempt_mid &&
               attempt_hit && apply_ctx_off >= 0 && canuse_ret_off >= 8 && canuse_ctx_off > canuse_ret_off &&
               update_cont_off >= 0 && update_ctx_off >= 0 && event_count_off >= 0 && has_vm_ctx_off >= 0;
    }
    bool valid_all(const KilnBuildInfo& build) const noexcept {
        if (!build.verified || !build.hooks_enabled) return false;
        return valid_first_eight() && capture_mid && capture_cont_off >= 0 && capture_status_off >= 0 &&
               capture_reg_off >= 0;
    }
};

// Runtime callbacks invoked by MidAdapter (bound to gf::items::jobStorage / gf::world::currentEntityId / GetCurrentThreadId
// in gamedata_buff_slots.cpp, or fake lambdas in host adapter tests).
struct AdapterEnv {
    uintptr_t (*job_storage)(uintptr_t job, void* user) = nullptr;
    uint32_t (*current_entity)(uintptr_t program_ctx, void* user) = nullptr;
    uint32_t (*current_tid)(void* user) = nullptr;
    void* user = nullptr;
};

// Portable register-level mid-hook dispatcher over KilnRegisters*. Used directly by both gamedata_buff_slots.cpp
// and host adapter tests so register preservation, RIP jumps and stack reads are tested verbatim.
class MidAdapter {
   public:
    MidAdapter(Manager& mgr, const HookSites& sites, AdapterEnv env) noexcept : mgr_(mgr), s_(sites), env_(env) {}

    // Hook 1: BuffApplyFindCall (5-byte CALL FindSlot in ApplyBuffCore).
    void on_apply_find_call(KilnRegisters* r) {
        if (!r || !r->rcx || !r->rdx || !r->r8 || !r->r9 || !r->rsp) return;
        const uintptr_t storage = storage_from_ctx_slot(r->rsp + static_cast<uintptr_t>(s_.apply_ctx_off));
        if (!storage) return;
        uint32_t forced_old = 0;
        uint8_t has_forced = 0;
        // kiln-game-value: sigdb @gamedata/BuffFindSlot.loop (OptionalOld: u32 old_type at +0, u8 present at +4)
        if (!rd(r->r9, &forced_old, sizeof forced_old) || !rd(r->r9 + 4, &has_forced, sizeof has_forced)) return;
        const uint32_t target = static_cast<uint32_t>(r->r14);
        // kiln-game-value: sigdb rules/BuffConsumed and gamedata/BuffApplyFindCall. Only the consuming
        // event keeps the item in EDI. Apply saves RDI at entry RSP - 0x18 and sets RBP = entry RSP - 0x548.
        uintptr_t ret = 0;
        uint32_t item = 0;
        if (s_.consume_ret && r->rbp && rd(r->rbp + 0x548, &ret, sizeof ret) && ret == s_.consume_ret)  // kiln-game-value: sigdb gamedata/BuffApplyFindCall, Apply return address
            (void)rd(r->rbp + 0x530, &item, sizeof item);  // kiln-game-value: sigdb rules/BuffConsumed, saved EDI
        const uint32_t tid = env_.current_tid ? env_.current_tid(env_.user) : 0u;
        const LookupOutcome lo = mgr_.on_find_slot(storage, target, r->rdx, r->r8, has_forced != 0, forced_old,
                                                   /*read_only=*/false, r->rsp, tid, item, true);
        if (lo.action != LookupAction::Handled) return;
        if (!wr(r->rcx, &lo.result, sizeof lo.result)) return;
        r->rax = r->rcx;
        r->rip = s_.apply_find_call + 5u;
    }

    // Hook 2: BuffCanUseFindCall (5-byte CALL FindSlot in CanUseBuff).
    void on_can_use_find_call(KilnRegisters* r) {
        if (!r || !r->rcx || !r->rdx || !r->r8 || !r->r9 || !r->rsp) return;
        const uintptr_t storage = storage_from_ctx_slot(r->rsp + static_cast<uintptr_t>(s_.canuse_ctx_off));
        if (!storage) return;
        uint32_t forced_old = 0;
        uint8_t has_forced = 0;
        // kiln-game-value: sigdb @gamedata/BuffFindSlot.loop (OptionalOld: u32 old_type at +0, u8 present at +4)
        if (!rd(r->r9, &forced_old, sizeof forced_old) || !rd(r->r9 + 4, &has_forced, sizeof has_forced)) return;
        uintptr_t ret_addr = 0;
        (void)rd(r->rsp + static_cast<uintptr_t>(s_.canuse_ret_off), &ret_addr, sizeof ret_addr);
        // kiln-game-value: sigdb gamedata/BuffCanUseCallA/B. CanUse saves the caller's RSI and RBP
        // at entry RSP + 0x18 and +0x10. A keeps ItemInfo in RSI. B looked up [caller RBP - 0x28].
        uint32_t item = 0;
        uintptr_t saved = 0;
        if (s_.canuse_ret_a && ret_addr == s_.canuse_ret_a &&
            rd(r->rsp + s_.canuse_ret_off + 0x18, &saved, sizeof saved) && saved)  // kiln-game-value: sigdb gamedata/BuffCanUseCallA, saved RSI
            (void)rd(saved, &item, sizeof item);
        if (s_.canuse_ret_b && ret_addr == s_.canuse_ret_b &&
            rd(r->rsp + s_.canuse_ret_off + 0x10, &saved, sizeof saved) && saved >= 0x28)  // kiln-game-value: sigdb gamedata/BuffCanUseCallB, saved RBP
            (void)rd(saved - 0x28, &item, sizeof item);  // kiln-game-value: sigdb gamedata/BuffCanUseCallB, item ID in caller frame
        const bool known_caller = (s_.canuse_ret_a && ret_addr == s_.canuse_ret_a) ||
                                  (s_.canuse_ret_b && ret_addr == s_.canuse_ret_b);
        const uint32_t tid = env_.current_tid ? env_.current_tid(env_.user) : 0u;
        const LookupOutcome lo = mgr_.on_find_slot(storage, /*target_entity=*/0u, r->rdx, r->r8, has_forced != 0,
                                                   forced_old, /*read_only=*/true, r->rsp, tid, item, known_caller);
        if (lo.action != LookupAction::Handled) return;
        if (!wr(r->rcx, &lo.result, sizeof lo.result)) return;
        r->rax = r->rcx;
        r->rip = s_.canuse_find_call + 5u;
    }

    // Hook 3: BuffRemoveMid (right after physical Buff scan inside Remove leaf).
    void on_remove_mid(KilnRegisters* r) {
        if (!r || !mgr_.active()) return;
        const uintptr_t container = r->r10;
        const uint32_t type_id = static_cast<uint32_t>(r->rdx);
        if (!container || !type_id) return;
        if (mgr_.physical_buff_has_type(container, type_id)) return;
        if (mgr_.on_remove_after(container, type_id, false)) {
            r->r8 = (r->r8 & ~uintptr_t{0xFFu}) | uintptr_t{1u};
        }
    }

    // Hook 4: BuffUpdateExit (exit of physical Buff loop in update_buffcontainer).
    void on_update_exit(KilnRegisters* r) {
        if (!r || !r->rsp || !mgr_.active()) return;
        uintptr_t container = 0;
        uintptr_t program_ctx = 0;
        if (!rd(r->rsp + static_cast<uintptr_t>(s_.update_cont_off), &container, sizeof container) || !container) return;
        if (!rd(r->rsp + static_cast<uintptr_t>(s_.update_ctx_off), &program_ctx, sizeof program_ctx) || !program_ctx)
            return;
        const uintptr_t storage = storage_from_ctx(program_ctx);
        if (!storage) return;
        uint32_t entity = 0;
        const uintptr_t phys_end = container + static_cast<uintptr_t>(mgr_.layout().buffs_off) +
                                   static_cast<uintptr_t>(mgr_.layout().window_bytes);
        if (r->rsi == phys_end && env_.current_entity) entity = env_.current_entity(program_ctx, env_.user);
        const CleanupOutcome co = mgr_.on_cleanup_exit(storage, entity, container, r->rsi);
        if (co.jump_to_bank) {
            r->rsi = reinterpret_cast<uintptr_t>(co.bank_ptr);
            r->r14 = static_cast<uintptr_t>(co.bank_count);
            r->rip = s_.update_body;
            return;
        }
        if (co.dirty_window) {
            r->r15 |= 1u;
        }
    }

    // Hook 5: BuffAppliedEvent (right after zeroing [rax+count_off] in AppliedBuffEvent builder).
    void on_applied_event(KilnRegisters* r) {
        if (!r || !mgr_.active()) return;
        if (static_cast<uint32_t>(r->rdx) != static_cast<uint32_t>(mgr_.layout().group_buff)) return;
        if (!r->rax || !r->rsi) return;
        const uint32_t extra = mgr_.count_bank_nonzero_types(r->rsi);
        if (extra > 0) {
            (void)wr(r->rax + static_cast<uintptr_t>(s_.event_count_off), &extra, sizeof extra);
        }
    }

    // Hook 6: BuffHasMid (right after BuffContainer lookup in hasBuff VM native).
    void on_has_mid(KilnRegisters* r) {
        if (!r || !r->rax || !mgr_.active()) return;
        const uint32_t type_id = static_cast<uint32_t>(r->rbx);
        if (!type_id) return;
        bool hit = false;
        uintptr_t storage = 0;
        uint32_t entity = 0;
        if (r->r14 && r->rsi) {
            uintptr_t vm_ctx = 0;
            if (rd(r->r14 + static_cast<uintptr_t>(s_.has_vm_ctx_off), &vm_ctx, sizeof vm_ctx) && vm_ctx) {
                storage = storage_from_ctx_slot(vm_ctx);
            }
            (void)rd(r->rsi, &entity, sizeof entity);
        }
        if (storage && entity) {
            hit = mgr_.bank_has_type_raw_for_entity(storage, entity, r->rax, type_id);
        } else {
            hit = mgr_.bank_has_type_raw(r->rax, type_id);
        }
        if (hit) r->rip = s_.has_hit;
    }

    // Hook 7: BuffLockMid (entry of Buff scan inside Lock helper).
    void on_lock_mid(KilnRegisters* r) {
        if (!r || !r->rdx || !mgr_.active()) return;
        const uint32_t type_id = static_cast<uint32_t>(r->r8);
        if (mgr_.bank_has_type_raw(r->rdx, type_id)) r->rip = s_.lock_hit;
    }

    // Hook 8: BuffAttemptMid (entry of inline Buff scan inside interaction_attempt).
    void on_attempt_mid(KilnRegisters* r) {
        if (!r || !r->rax || !mgr_.active()) return;
        const uint32_t type_id = static_cast<uint32_t>(r->rdx);
        if (mgr_.bank_has_type_raw(r->rax, type_id)) r->rip = s_.attempt_hit;
    }

    // Hook 9: BuffCaptureMid (entry of Buff loop inside characters/Capture).
    void on_capture_mid(KilnRegisters* r) {
        if (!r || !r->rbp || !r->r13 || !r->r15 || !mgr_.active()) return;
        uint32_t entity = 0;
        uintptr_t world = 0;
        if (!rd(r->r15, &entity, sizeof entity) || !rd(r->r15 + 8u, &world, sizeof world)) return;
        uintptr_t real_container = 0;
        uintptr_t registry = 0;
        uint8_t food_status = 0xFFu;
        if (!rd(r->rbp + static_cast<uintptr_t>(s_.capture_cont_off), &real_container, sizeof real_container) ||
            !rd(r->rbp + static_cast<uintptr_t>(s_.capture_reg_off), &registry, sizeof registry) ||
            !rd(r->rbp + static_cast<uintptr_t>(s_.capture_status_off), &food_status, sizeof food_status)) {
            return;
        }
        const uint32_t tid = env_.current_tid ? env_.current_tid(env_.user) : 0u;
        const CaptureOutcome co =
            mgr_.on_capture_buffs(world, entity, real_container, r->r13, registry, food_status, r->rsp, tid, r->r15);
        if (co.redirect && co.scratch_ptr) {
            r->r13 = reinterpret_cast<uintptr_t>(co.scratch_ptr);
        }
    }

   private:
    bool rd(uintptr_t at, void* dst, size_t n) const { return mgr_.mem().read(at, dst, n, mgr_.mem().user); }
    bool wr(uintptr_t at, const void* src, size_t n) const { return mgr_.mem().write(at, src, n, mgr_.mem().user); }

    uintptr_t storage_from_ctx(uintptr_t program_ctx) const {
        if (!program_ctx || !env_.job_storage) return 0;
        uintptr_t job = 0;
        if (!rd(program_ctx, &job, sizeof job) || !job) return 0;
        return env_.job_storage(job, env_.user);
    }

    uintptr_t storage_from_ctx_slot(uintptr_t slot_addr) const {
        uintptr_t program_ctx = 0;
        if (!rd(slot_addr, &program_ctx, sizeof program_ctx) || !program_ctx) return 0;
        return storage_from_ctx(program_ctx);
    }

    Manager& mgr_;
    HookSites s_;
    AdapterEnv env_;
};

// Null-safe bridge for gamedata_api.cpp, gamedata_packs.cpp, gamedata_clones.cpp so standalone host tests that
// compile individual gamedata files never depend on gamedata_buff_slots.cpp.
struct Bridge {
    std::atomic<void (*)(uintptr_t world, uint32_t kind)> world_ready{nullptr};
    std::atomic<void (*)()> world_reset{nullptr};
    std::atomic<void (*)(uint64_t step)> pre_tick{nullptr};
    std::atomic<void (*)()> content_changed{nullptr};
};
inline Bridge& bridge() noexcept {
    static Bridge b;
    return b;
}

// Runtime entry points (defined in gamedata_buff_slots.cpp; called from content.cpp).
void boot();
void arm(const KilnApi* api, KilnOwner owner);

}  // namespace kc::gd::buff_slots
