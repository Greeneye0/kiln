// SPDX-License-Identifier: MIT
// Host unit test (ASan/UBSan + TSan) for the 128-row player Buff room host model (gamedata_buff_slots.h, 0.2.0-dev.33.38).
// Models the exact 472-byte keen::ecs::BuffContainer layout with before/after canaries and all other groups populated
// (Food 4 + hunger marker + extendedFoodBuffSlots, Debuff 16, Rested 1, TerrainDebuff 1), an exact keen::BuffTypeCollectionResource
// static hash map for CaptureOne, and the game's FindSlot, ApplyBuffCore, CanUseBuff, Remove, update_buffcontainer (with
// timeout helper re-entry), AppliedBuffEvent count, hasBuff, Lock, interaction_attempt and characters/Capture paths.
#include <algorithm>
#include <array>
#include <atomic>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <functional>
#include <map>
#include <memory>
#include <set>
#include <string>
#include <thread>
#include <tuple>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

#include "../gamedata_buff_slots.h"

namespace {

namespace bs = kc::gd::buff_slots;
using kc::gd::span_arena::MemoryOps;

std::atomic<int> g_failed{0};
std::atomic<int> g_passed{0};

#define check(cond, what)                                                                         \
    do {                                                                                          \
        if (cond) {                                                                               \
            g_passed.fetch_add(1, std::memory_order_relaxed);                                     \
        } else {                                                                                  \
            g_failed.fetch_add(1, std::memory_order_relaxed);                                     \
            std::printf("FAILED %s:%d: %s\n", __FILE__, __LINE__, what);                          \
        }                                                                                         \
    } while (0)

bs::Layout stock_layout() {
    bs::Layout l;
    l.container_size = 0x1D8;
    l.food_off = 0x00;
    l.buffs_off = 0x30;
    l.debuffs_off = 0xF0;
    l.rested_off = 0x1B0;
    l.terrain_off = 0x1BC;
    l.extended_food_off = 0x1D0;
    l.row_stride = 0x0C;
    l.row_type_off = 0x04;
    l.row_cleansed_off = 0x08;
    l.window_count = 0x10;
    l.window_bytes = 0xC0;

    l.buff_type_size = 0xB8;
    l.bt_id_off = 0x00;
    l.bt_slot_off = 0x04;
    l.bt_hide_ui_off = 0x31;
    l.bt_show_tag_off = 0x32;
    l.bt_same_gem_off = 0x33;
    l.bt_color_off = 0x44;
    l.bt_hide_dur_off = 0x48;
    l.bt_saved_off = 0x4A;
    l.group_buff = 1;

    l.coll_entries_off = 0x00;
    l.coll_keys_off = 0x08;
    l.coll_values_off = 0x10;
    l.coll_buffs_off = 0x18;

    l.world_storage = 0x10;
    l.storage_kind = 0x08;
    return l;
}

// ---- Exact 472-byte BuffContainer with surrounding canaries --------------------------------------------------------
struct FakeBuffContainer {
    bs::BuffRow food[4]{};           // +0x00 .. +0x2F
    bs::BuffRow buffs[16]{};         // +0x30 .. +0xEF
    bs::BuffRow debuffs[16]{};       // +0xF0 .. +0x1AF
    bs::BuffRow rested[1]{};         // +0x1B0 .. +0x1BB
    bs::BuffRow terrain[1]{};        // +0x1BC .. +0x1C7
    int64_t hunger_start_time = 0;   // +0x1C8
    uint8_t extended_food = 0;       // +0x1D0
    uint8_t pad[7]{};                // +0x1D1 .. +0x1D7
};
static_assert(sizeof(FakeBuffContainer) == 0x1D8);
static_assert(offsetof(FakeBuffContainer, buffs) == 0x30);
static_assert(offsetof(FakeBuffContainer, debuffs) == 0xF0);
static_assert(offsetof(FakeBuffContainer, rested) == 0x1B0);
static_assert(offsetof(FakeBuffContainer, terrain) == 0x1BC);
static_assert(offsetof(FakeBuffContainer, extended_food) == 0x1D0);

struct GuardedContainer {
    uint64_t canary_pre[4] = {0xCAFEBABE11223344ull, 0xDEADBEEF55667788ull, 0x0123456789ABCDEFull, 0xFEDCBA9876543210ull};
    FakeBuffContainer c{};
    uint64_t canary_post[4] = {0x1111222233334444ull, 0x5555666677778888ull, 0x9999AAAABBBBCCCCull, 0xDDDDEEEEFFFF0000ull};

    // Baseline non-Buff bytes to verify Food, Debuff, Rested, TerrainDebuff and canaries never corrupt.
    FakeBuffContainer baseline{};

    void populate_other_groups() {
        c.food[0] = {9001, 0x89CB0B34u, 0};  // hunger marker
        c.food[1] = {9002, 0xF00D0001u, 0};
        c.food[2] = {9003, 0xF00D0002u, 0};
        c.food[3] = {9004, 0xF00D0003u, 0};
        for (uint32_t i = 0; i < 16; ++i) c.debuffs[i] = {9100 + i, 0xDEB00000u + i, 0};
        c.rested[0] = {9200, 0xAE570001u, 0};
        c.terrain[0] = {9300, 0x7E440001u, 0};
        c.hunger_start_time = 123456789LL;
        c.extended_food = 1;
        baseline = c;
    }

    bool invariants_ok() const {
        const GuardedContainer fresh{};
        if (std::memcmp(canary_pre, fresh.canary_pre, sizeof canary_pre) != 0) return false;
        if (std::memcmp(canary_post, fresh.canary_post, sizeof canary_post) != 0) return false;
        if (std::memcmp(c.food, baseline.food, sizeof c.food) != 0) return false;
        if (std::memcmp(c.debuffs, baseline.debuffs, sizeof c.debuffs) != 0) return false;
        if (std::memcmp(c.rested, baseline.rested, sizeof c.rested) != 0) return false;
        if (std::memcmp(c.terrain, baseline.terrain, sizeof c.terrain) != 0) return false;
        if (c.hunger_start_time != baseline.hunger_start_time) return false;
        if (c.extended_food != baseline.extended_food) return false;
        return true;
    }

    uintptr_t addr() noexcept { return reinterpret_cast<uintptr_t>(&c); }
};

// ---- Exact 184-byte keen::BuffType ---------------------------------------------------------------------------------
struct FakeBuffType {
    uint8_t bytes[0xB8]{};
    void set(uint32_t id, uint8_t slot, uint8_t apply_type, bool saved, bool hide_ui, bool show_tag = false,
             bool same_gem = false, uint32_t color = 0, bool hide_dur = false) {
        std::memset(bytes, 0, sizeof bytes);
        std::memcpy(bytes + 0x00, &id, 4);
        bytes[0x04] = slot;
        bytes[0x05] = apply_type;  // 0=Invalid, 1=ResetTime, 2=ReplaceAtEnd, 3=Replace
        bytes[0x31] = hide_ui ? 1 : 0;
        bytes[0x32] = show_tag ? 1 : 0;
        bytes[0x33] = same_gem ? 1 : 0;
        std::memcpy(bytes + 0x44, &color, 4);
        bytes[0x48] = hide_dur ? 1 : 0;
        bytes[0x4A] = saved ? 1 : 0;
    }
    uintptr_t addr() const noexcept { return reinterpret_cast<uintptr_t>(bytes); }
    uint32_t id() const noexcept {
        uint32_t v = 0;
        std::memcpy(&v, bytes, 4);
        return v;
    }
    uint8_t slot() const noexcept { return bytes[0x04]; }
    uint8_t apply_type() const noexcept { return bytes[0x05]; }
    bool saved() const noexcept { return bytes[0x4A] != 0; }
};

// ---- Exact keen::BuffTypeCollectionResource builder (matches CaptureOne 0x730246..0x730305) ------------------------
struct FakeBuffCollection {
    std::vector<uint8_t> blob;

    void build(const std::vector<FakeBuffType>& defs) {
        uint32_t buckets = 16;
        while (buckets < defs.size() * 2) buckets <<= 1;

        std::vector<std::vector<std::pair<uint32_t, uint32_t>>> chains(buckets);
        for (uint32_t i = 0; i < defs.size(); ++i) {
            chains[defs[i].id() & (buckets - 1)].push_back({defs[i].id(), i});
        }

        std::vector<uint64_t> entries(buckets, 0);
        std::vector<uint32_t> keys;
        std::vector<uint32_t> values;
        for (uint32_t b = 0; b < buckets; ++b) {
            const uint32_t start = static_cast<uint32_t>(keys.size());
            const uint32_t len = static_cast<uint32_t>(chains[b].size());
            entries[b] = static_cast<uint64_t>(start) | (static_cast<uint64_t>(len) << 32);
            for (const auto& kv : chains[b]) {
                keys.push_back(kv.first);
                values.push_back(kv.second);
            }
        }

        // Header: 4 BlobArrays (32 bytes total): +0 entries, +8 keys, +16 values, +24 buffs.
        const size_t entries_off = 32;
        const size_t keys_off = entries_off + entries.size() * 8;
        const size_t values_off = keys_off + keys.size() * 4;
        const size_t buffs_off = (values_off + values.size() * 4 + 7) & ~size_t(7);
        const size_t total = buffs_off + defs.size() * sizeof(FakeBuffType);
        blob.assign(total, 0);

        auto put_ba = [&](size_t hdr_off, size_t data_off, uint32_t count) {
            const int32_t rel = count ? static_cast<int32_t>(data_off - hdr_off) : 0;
            std::memcpy(blob.data() + hdr_off, &rel, 4);
            std::memcpy(blob.data() + hdr_off + 4, &count, 4);
        };
        put_ba(0x00, entries_off, buckets);
        put_ba(0x08, keys_off, static_cast<uint32_t>(keys.size()));
        put_ba(0x10, values_off, static_cast<uint32_t>(values.size()));
        put_ba(0x18, buffs_off, static_cast<uint32_t>(defs.size()));

        if (!entries.empty()) std::memcpy(blob.data() + entries_off, entries.data(), entries.size() * 8);
        if (!keys.empty()) std::memcpy(blob.data() + keys_off, keys.data(), keys.size() * 4);
        if (!values.empty()) std::memcpy(blob.data() + values_off, values.data(), values.size() * 4);
        for (size_t i = 0; i < defs.size(); ++i) {
            std::memcpy(blob.data() + buffs_off + i * sizeof(FakeBuffType), defs[i].bytes, sizeof(FakeBuffType));
        }
    }

    uintptr_t addr() const noexcept { return reinterpret_cast<uintptr_t>(blob.data()); }
};

struct FakeWorld {
    uint8_t pad[0x10]{};
    struct Storage {
        uint8_t pad0[0x08]{};
        uint8_t kind = 0;  // 0 = server, 1 = prediction, 2 = client
        uint8_t pad1[0x07]{};
    } storage{};
    uintptr_t addr() const noexcept { return reinterpret_cast<uintptr_t>(this); }
    uintptr_t storage_addr() const noexcept { return reinterpret_cast<uintptr_t>(&storage); }
};

KilnBuffRoomBudget make_budget(uint32_t sz = sizeof(KilnBuffRoomBudget)) {
    KilnBuffRoomBudget b{};
    b.size = sz;
    return b;
}

// ---- Exact stock FindSlot, Remove, cleanup loop & CaptureOne simulator ---------------------------------------------
bs::FindSlotResult stock_find_slot(FakeBuffContainer* c, const FakeBuffType* t, bool has_forced, uint32_t forced_old) {
    bs::FindSlotResult res{};
    if (!t) return res;
    bs::BuffRow* arr = nullptr;
    uint32_t n = 0;
    switch (t->slot()) {
        case 0: arr = c->food; n = c->extended_food ? 4u : 3u; break;
        case 1: arr = c->buffs; n = 16u; break;
        case 2: arr = c->debuffs; n = 16u; break;
        case 3: arr = c->rested; n = 1u; break;
        case 4: arr = c->terrain; n = 1u; break;
        default: return res;
    }
    bs::BuffRow* pick = nullptr;
    for (uint32_t i = 0; i < n; ++i) {
        if (has_forced) {
            if (arr[i].type == forced_old) {
                pick = &arr[i];
                break;
            }
        } else {
            if (arr[i].type == t->id()) {
                pick = &arr[i];
                break;
            }
            if (arr[i].entity == 0) pick = &arr[i];
        }
    }
    if (!pick) return res;
    res.status = bs::kFindSlotOk;
    res.zero = 0;
    res.slot = pick;
    return res;
}

bool stock_remove(FakeBuffContainer* c, uint32_t type) {
    bool hit = false;
    auto mark = [&](bs::BuffRow* arr, uint32_t n) {
        for (uint32_t i = 0; i < n; ++i) {
            if (arr[i].type == type) {
                arr[i].set_cleansed();
                hit = true;
                break;
            }
        }
    };
    mark(c->food, 4);
    mark(c->buffs, 16);
    mark(c->debuffs, 16);
    mark(c->terrain, 1);
    mark(c->rested, 1);
    return hit;
}

bool stock_has_buff(const FakeBuffContainer* c, uint32_t type) {
    for (uint32_t i = 0; i < 16; ++i) if (c->debuffs[i].type == type) return true;
    for (uint32_t i = 0; i < 16; ++i) if (c->buffs[i].type == type) return true;
    if (c->terrain[0].type == type) return true;
    for (uint32_t i = 0; i < 4; ++i) if (c->food[i].type == type) return true;
    return false;
}

bool stock_lock_match(const FakeBuffContainer* c, uint32_t key) {
    for (uint32_t i = 0; i < 16; ++i) if (c->buffs[i].type == key) return true;
    for (uint32_t i = 0; i < 16; ++i) if (c->debuffs[i].type == key) return true;
    for (uint32_t i = 0; i < 4; ++i) if (c->food[i].type == key) return true;
    return false;
}

uint32_t stock_count_buff_types(const FakeBuffContainer* c) {
    uint32_t n = 0;
    for (uint32_t i = 0; i < 16; ++i)
        if (c->buffs[i].type != 0) ++n;
    return n;
}

// Helper to build a PolicySnapshot from a vector of FakeBuffTypes + key sets.
std::shared_ptr<bs::PolicySnapshot> make_policy(const std::vector<FakeBuffType>& defs,
                                                const std::unordered_set<uint32_t>& interaction_keys = {},
                                                const std::unordered_set<uint32_t>& preflight_keys = {},
                                                bool valid = true) {
    auto pol = std::make_shared<bs::PolicySnapshot>();
    pol->valid = valid;
    pol->group_buff = 1;
    if (!valid) pol->why = "test invalid policy";
    for (const FakeBuffType& d : defs) {
        bs::BuffMeta m{};
        m.type_id = d.id();
        m.slot = d.slot();
        m.known = true;
        m.is_saved = d.bytes[0x4A] != 0;
        m.hide_in_ui = d.bytes[0x31] != 0;
        m.show_as_tag = d.bytes[0x32] != 0;
        m.requires_same_gem = d.bytes[0x33] != 0;
        uint32_t col = 0;
        std::memcpy(&col, d.bytes + 0x44, 4);
        m.has_color = col != 0;
        m.hide_duration_in_ui = d.bytes[0x48] != 0;
        m.interaction_key = interaction_keys.count(m.type_id) != 0;
        m.preflight_key = preflight_keys.count(m.type_id) != 0;
        pol->by_id[m.type_id] = m;
    }
    return pol;
}

// Simulated engine harness wiring all 9 hooks to a real Manager instance.
struct SimHarness {
    bs::Layout layout = stock_layout();
    bs::Manager mgr{layout};
    FakeWorld world{};
    std::vector<FakeBuffType> defs;
    std::unordered_map<uint32_t, size_t> def_by_id;
    FakeBuffCollection collection;
    uint32_t next_entity = 10000;
    std::unordered_set<uint32_t> alive_entities;
    std::unordered_map<uint32_t, uint32_t> timeout_followup;  // buff type -> follow-up type on expiry
    std::unordered_set<uint32_t> expired_entities;
    uint32_t last_event_count = 0;
    bool fail_next_spawn = false;

    void init_defs(std::vector<FakeBuffType> d, const std::unordered_set<uint32_t>& ikeys = {},
                   const std::unordered_set<uint32_t>& pkeys = {}) {
        defs = std::move(d);
        def_by_id.clear();
        for (size_t i = 0; i < defs.size(); ++i) def_by_id[defs[i].id()] = i;
        collection.build(defs);
        mgr.set_policy(make_policy(defs, ikeys, pkeys, true));
        mgr.begin_world(world.addr(), world.storage_addr());
        mgr.set_active(true);
    }

    const FakeBuffType* def(uint32_t id) const {
        const auto it = def_by_id.find(id);
        return it == def_by_id.end() ? nullptr : &defs[it->second];
    }

    // Hooked CanUseBuff (read-only)
    bool can_use(GuardedContainer& gc, uint32_t type_id, uint32_t item_id = 0, uint32_t* old_entity_out = nullptr) {
        const FakeBuffType* t = def(type_id);
        if (!t) return false;
        const bs::LookupOutcome lo = mgr.on_find_slot(world.storage_addr(), 0, gc.addr(), t->addr(), false, 0, true,
                                                      0x20000, 1, item_id, true);
        bs::FindSlotResult res = (lo.action == bs::LookupAction::Handled)
                                     ? lo.result
                                     : stock_find_slot(&gc.c, t, false, 0);
        if (res.status != 0 || !res.slot) return false;
        if (res.slot->entity == 0) return true;
        if (old_entity_out) *old_entity_out = res.slot->entity;
        if (t->apply_type() == 0) return false;  // Invalid
        return true;
    }

    // Hooked ApplyBuffCore -> returns new/refreshed entity id (0 on failure)
    uint32_t apply(uint32_t player, GuardedContainer& gc, uint32_t type_id, bool has_forced = false,
                   uint32_t forced_old = 0, uintptr_t rsp = 0x20000, uint32_t tid = 1, uint32_t item_id = 0,
                   std::function<void()> on_mid_spawn = nullptr) {
        const FakeBuffType* t = def(type_id);
        if (!t) return 0;
        const bs::LookupOutcome lo = mgr.on_find_slot(world.storage_addr(), player, gc.addr(), t->addr(), has_forced,
                                                      forced_old, false, rsp, tid, item_id, true);
        bs::FindSlotResult res = (lo.action == bs::LookupAction::Handled)
                                     ? lo.result
                                     : stock_find_slot(&gc.c, t, has_forced, forced_old);
        if (res.status != 0 || !res.slot) return 0;

        bs::BuffRow* row = res.slot;
        if (row->entity != 0) {
            uint8_t policy = t->apply_type();
            if (row->type != t->id()) policy = 3;  // forced different type -> Replace
            if (policy == 0) return 0;             // Invalid
            if (policy == 1) {
                // ResetTime: keep entity, emit AppliedBuffEvent without rewriting row
                last_event_count = mgr.count_bank_nonzero_types(gc.addr()) + stock_count_buff_types(&gc.c);
                return row->entity;
            }
            // Replace / ReplaceAtEnd: destroy old entity, clear entity at 0x161270 before creating new
            alive_entities.erase(row->entity);
            row->entity = 0;
        }

        if (on_mid_spawn) on_mid_spawn();

        if (fail_next_spawn) {
            fail_next_spawn = false;
            return 0;  // matches 0x162441: entity remains 0, old type stays, status 0
        }

        const uint32_t eid = ++next_entity;
        alive_entities.insert(eid);
        row->entity = eid;    // 0x1623f9
        row->type = t->id();  // 0x16244e
        last_event_count = mgr.count_bank_nonzero_types(gc.addr()) + stock_count_buff_types(&gc.c);
        return eid;
    }

    // Hooked Remove
    bool remove(GuardedContainer& gc, uint32_t type_id) {
        const bool phys_hit = mgr.physical_buff_has_type(gc.addr(), type_id);
        bool hit = stock_remove(&gc.c, type_id);
        if (mgr.on_remove_after(gc.addr(), type_id, phys_hit)) hit = true;
        return hit;
    }

    // Hooked hasBuff, Lock, interaction_attempt
    bool has_buff(uint32_t player, GuardedContainer& gc, uint32_t type_id) const {
        if (mgr.bank_has_type_raw_for_entity(world.storage_addr(), player, gc.addr(), type_id)) return true;
        return stock_has_buff(&gc.c, type_id);
    }

    bool lock_matches(GuardedContainer& gc, uint32_t key) const {
        if (mgr.bank_has_type_raw(gc.addr(), key)) return true;
        return stock_lock_match(&gc.c, key);
    }

    // Exact 2-pass update_buffcontainer simulator (with 0x5e590 timeout follow-up re-entry!).
    // Returns final R15B dirty bit.
    bool run_cleanup(uint32_t player, GuardedContainer& gc, bool food_dirty_r13b = false) {
        bool r15b = false;

        auto run_span = [&](bs::BuffRow* arr, uint32_t count) {
            for (uint32_t i = 0; i < count; ++i) {
                bs::BuffRow* rsi = &arr[i];
                bool destroy_queued = false;
                if (rsi->cleansed()) {
                    alive_entities.erase(rsi->entity);
                    destroy_queued = true;
                } else if (rsi->entity != 0) {
                    // Timeout helper 0x5e590
                    if (expired_entities.count(rsi->entity)) {
                        const auto it = timeout_followup.find(rsi->type);
                        if (it != timeout_followup.end()) {
                            const uint32_t ftype = it->second;
                            const FakeBuffType* ft = def(ftype);
                            const bool same_group = (ft && ft->slot() == 1);
                            const uint32_t old_type = rsi->type;
                            const uint32_t applied = apply(player, gc, ftype, same_group, same_group ? old_type : 0, 0x1E000, 1);
                            if (applied != 0) {
                                if (!same_group) remove(gc, old_type);
                                continue;  // 0x5e590 returned AL=1 -> skip existence check
                            }
                        }
                    }
                }
                if (rsi->entity == 0) continue;
                if (destroy_queued || !alive_entities.count(rsi->entity)) {
                    r15b = true;
                    rsi->clear();
                }
            }
        };

        // Pass 1: physical Buff[0..15]
        run_span(gc.c.buffs, 16);
        uintptr_t rsi = reinterpret_cast<uintptr_t>(gc.c.buffs + 16);
        bs::CleanupOutcome co = mgr.on_cleanup_exit(world.storage_addr(), player, gc.addr(), rsi);
        if (co.jump_to_bank) {
            // Pass 2: bank[0..bank_count-1]
            run_span(co.bank_ptr, co.bank_count);
            rsi = reinterpret_cast<uintptr_t>(co.bank_ptr + co.bank_count);
            co = mgr.on_cleanup_exit(world.storage_addr(), player, gc.addr(), rsi);
            check(!co.jump_to_bank, "second cleanup exit must never re-enter bank loop");
        }
        if (co.dirty_window) r15b = true;
        // Displaced `or r15b, r13b`
        r15b = r15b || food_dirty_r13b;
        return r15b;
    }

    // Exact Capture simulator returning the list of captured Buff type IDs (and asserting live bytes unchanged!).
    std::vector<uint32_t> run_capture(uint32_t player, GuardedContainer& gc, uint8_t food_status = 0,
                                      bs::CaptureOutcome* co_out = nullptr, uintptr_t reg_override = 0,
                                      uintptr_t rsp = 0x20000, uint32_t tid = 1, bool finish_after = true) {
        std::array<bs::BuffRow, 16> before_phys{};
        std::memcpy(before_phys.data(), gc.c.buffs, sizeof before_phys);

        const uintptr_t r13_init = reinterpret_cast<uintptr_t>(gc.c.buffs);
        const uintptr_t reg = reg_override ? reg_override : collection.addr();
        bs::CaptureOutcome co = mgr.on_capture_buffs(world.addr(), player, gc.addr(), r13_init, reg, food_status, rsp, tid, rsp);
        if (co_out) *co_out = co;

        const bs::BuffRow* cursor = co.redirect ? co.scratch_ptr : gc.c.buffs;
        std::vector<uint32_t> captured;
        if (food_status == 0) {
            for (uint32_t i = 0; i < 16; ++i) {
                const bs::BuffRow& r = cursor[i];
                if (!r.occupied() || r.cleansed()) continue;
                bool err = false;
                if (bs::capture_type_is_saved(reg, r.type, layout, kc::gd::span_arena::default_memory_ops(), &err) && !err) {
                    captured.push_back(r.type);
                }
            }
        }

        if (finish_after) mgr.on_capture_after(world.addr(), player, rsp);

        // Live container must be byte-for-byte untouched by capture!
        check(std::memcmp(before_phys.data(), gc.c.buffs, sizeof before_phys) == 0,
              "capture must never mutate live physical BuffContainer rows");
        check(gc.invariants_ok(), "capture preserved canaries and all other groups");
        return captured;
    }

    // Collect multiset of all live (entity, type, state) across window + bank for conservation checks.
    std::vector<std::tuple<uint32_t, uint32_t, uint32_t>> all_occupied(uint32_t player, const GuardedContainer& gc) const {
        std::vector<std::tuple<uint32_t, uint32_t, uint32_t>> v;
        for (const bs::BuffRow& r : gc.c.buffs)
            if (r.occupied()) v.emplace_back(r.entity, r.type, r.state);
        KilnBuffRoomRow rows[112]{};
        uint32_t cnt = 0;
        if (mgr.service_rows(player, true, rows, 112, &cnt) == KILN_OK) {
            for (uint32_t i = 0; i < cnt && i < 112; ++i)
                if (rows[i].entity) v.emplace_back(rows[i].entity, rows[i].type, rows[i].state);
        }
        std::sort(v.begin(), v.end());
        return v;
    }
};

// Build a rich set of 150 test BuffTypes:
//  1001..1045: saved, visible
//  2001..2045: unsaved, safely hidden (hideInUi=1, no tag/gem/color)
//  3001..3025: unsaved, visible, timer visible (hideDurationInUi=0)
//  4001..4025: unsaved, visible, timer hidden (hideDurationInUi=1: worn gear/perks)
//  5001: hidden but showAsTag=1 (display-relevant!)
//  5002: hidden but requiresSameGemForDisplay=1 (display-relevant!)
//  5003: hidden but color=0xFF00FF00 (display-relevant!)
//  6001..6020: interaction keys (some hidden, some saved)
//  7001..7010: preflight keys (ItemInfo.equipment.appliedBuff, some hidden)
//  8001: applyType=0 (Invalid), 8002: applyType=1 (ResetTime), 8003: applyType=2 (ReplaceAtEnd), 8004: applyType=3 (Replace)
//  9001: Debuff group (slot=2), 9002: Food group (slot=0)
std::vector<FakeBuffType> standard_defs(std::unordered_set<uint32_t>& ikeys, std::unordered_set<uint32_t>& pkeys) {
    std::vector<FakeBuffType> d;
    auto add = [&](uint32_t id, uint8_t slot, uint8_t at, bool saved, bool hide, bool tag = false, bool gem = false,
                   uint32_t col = 0, bool hdur = false) {
        FakeBuffType t;
        t.set(id, slot, at, saved, hide, tag, gem, col, hdur);
        d.push_back(t);
    };
    for (uint32_t i = 0; i < 45; ++i) add(1001 + i, 1, 3, true, false);
    for (uint32_t i = 0; i < 45; ++i) add(2001 + i, 1, 3, false, true);
    for (uint32_t i = 0; i < 25; ++i) add(3001 + i, 1, 3, false, false, false, false, 0, false);
    for (uint32_t i = 0; i < 25; ++i) add(4001 + i, 1, 3, false, false, false, false, 0, true);
    add(5001, 1, 3, false, true, true, false, 0, false);
    add(5002, 1, 3, false, true, false, true, 0, false);
    add(5003, 1, 3, false, true, false, false, 0xFF00FF00u, false);
    for (uint32_t i = 0; i < 20; ++i) {
        add(6001 + i, 1, 3, i < 5, i >= 5);  // first 5 saved+visible, next 15 hidden unsaved interaction keys!
        ikeys.insert(6001 + i);
    }
    for (uint32_t i = 0; i < 10; ++i) {
        add(7001 + i, 1, 3, i < 3, i >= 3);  // first 3 saved+visible, next 7 hidden unsaved preflight keys!
        pkeys.insert(7001 + i);
    }
    add(8001, 1, 0, false, false);  // Invalid
    add(8002, 1, 1, false, false);  // ResetTime
    add(8003, 1, 2, false, false);  // ReplaceAtEnd
    add(8004, 1, 3, false, false);  // Replace
    add(9001, 2, 3, true, false);   // Debuff
    add(9002, 0, 3, true, false);   // Food
    return d;
}

// ---- Test 1: Layout validation & differential check through 0..15 --------------------------------------------------
void test_layout_and_stock_parity() {
    bs::Layout l = stock_layout();
    check(l.valid(), "stock layout is valid");
    bs::Layout bad = l;
    bad.window_count = 15;
    check(!bad.valid(), "wrong window_count rejected");
    bad = l;
    bad.row_stride = 16;
    check(!bad.valid(), "wrong row_stride rejected");
    bad = l;
    bad.debuffs_off = bad.buffs_off + 0xB0;
    check(!bad.valid(), "overlapping debuffs_off rejected");

    std::unordered_set<uint32_t> ik, pk;
    auto defs = standard_defs(ik, pk);
    SimHarness h;
    h.init_defs(defs, ik, pk);

    GuardedContainer gc;
    gc.populate_other_groups();
    bs::PlayerRecord pr{1, 0x41, 10, gc.addr()};
    h.mgr.sync_players(h.world.addr(), &pr, 1);

    // Apply 15 buffs: zero bank activation, identical to stock FindSlot (fills from slot 15 down to slot 1!).
    for (uint32_t i = 0; i < 15; ++i) {
        const uint32_t eid = h.apply(1, gc, 2001 + i);
        check(eid != 0, "apply 0..14 succeeds");
        check(gc.c.buffs[15 - i].entity == eid && gc.c.buffs[15 - i].type == 2001 + i,
              "stock last-free fills slots 15 down to 1");
    }
    check(gc.c.buffs[0].entity == 0, "slot 0 remains free at 15 buffs");
    const bool dirty = h.run_cleanup(1, gc);
    check(!dirty, "cleanup at 15 buffs does not move anything or mark dirty");
    uint32_t bank_cnt = 99;
    check(h.mgr.service_rows(1, true, nullptr, 0, &bank_cnt) == KILN_OK && bank_cnt == 0,
          "bank stays empty below 16 buffs");
    check(gc.invariants_ok(), "canaries and other groups intact after 15 buffs");

    // Non-Buff groups (Debuff/Food) always fall through untouched.
    const bs::LookupOutcome lo_deb = h.mgr.on_find_slot(h.world.storage_addr(), 1, gc.addr(), h.def(9001)->addr(),
                                                        false, 0, false, 0x20000, 1);
    check(lo_deb.action == bs::LookupAction::Fallthrough, "Debuff group always falls through");
    const bs::LookupOutcome lo_food = h.mgr.on_find_slot(h.world.storage_addr(), 1, gc.addr(), h.def(9002)->addr(),
                                                         false, 0, false, 0x20000, 1);
    check(lo_food.action == bs::LookupAction::Fallthrough, "Food group always falls through");

    // Prediction/client storage (kind != 0) always falls through untouched.
    FakeWorld client_world{};
    client_world.storage.kind = 2;
    const bs::LookupOutcome lo_cli = h.mgr.on_find_slot(client_world.storage_addr(), 1, gc.addr(), h.def(2001)->addr(),
                                                        false, 0, false, 0x20000, 1);
    check(lo_cli.action == bs::LookupAction::Fallthrough, "client world storage always falls through");
}

// ---- Test 2: Spill at 16 (Correction #1), join orders, fallback priority & idempotency -----------------------------
void test_window_policy_and_spill_at_16() {
    std::unordered_set<uint32_t> ik, pk;
    auto defs = standard_defs(ik, pk);

    // Case A: 15 saved + 1 hidden unsaved -> both join orders produce 15 saved in window + 1 hidden in bank!
    for (int order = 0; order < 2; ++order) {
        SimHarness h;
        h.init_defs(defs, ik, pk);
        GuardedContainer gc;
        gc.populate_other_groups();
        bs::PlayerRecord pr{1, 0x41, 10, gc.addr()};
        h.mgr.sync_players(h.world.addr(), &pr, 1);

        if (order == 0) {
            for (uint32_t i = 0; i < 15; ++i) check(h.apply(1, gc, 1001 + i) != 0, "apply 15 saved");
            check(h.apply(1, gc, 2001) != 0, "apply 16th hidden");
        } else {
            check(h.apply(1, gc, 2001) != 0, "apply hidden first");
            for (uint32_t i = 0; i < 15; ++i) check(h.apply(1, gc, 1001 + i) != 0, "apply 15 saved after hidden");
        }

        const auto before = h.all_occupied(1, gc);
        const bool dirty1 = h.run_cleanup(1, gc);
        check(dirty1, "spill at 16 marks BuffContainer dirty");
        check(h.all_occupied(1, gc) == before, "entity conservation across spill at 16");

        KilnBuffRoomBudget b = make_budget();
        check(h.mgr.service_budget(1, gc.addr(), true, true, &b) == KILN_OK, "budget ok");
        check(b.active == 1 && b.capacity == 128 && b.used == 16 && b.window_used == 15 && b.bank_used == 1 &&
                  b.saved == 15 && b.saved_over == 0,
              "15 in window (1 vacancy) + 1 hidden in bank");
        check(h.mgr.service_contains(1, 2001) == 1, "hidden buff 2001 is in bank");

        // Second pass must be an exact no-op with dirty == false!
        const bool dirty2 = h.run_cleanup(1, gc);
        check(!dirty2, "second cleanup pass is a no-op with dirty=false");
        h.mgr.set_policy(make_policy(defs, ik, pk, false));
        check(h.mgr.service_contains(1, 2001) == 1 && h.mgr.active(),
              "incomplete registry refresh cannot orphan a live bank");
        // Stock cleanup clears the first qword and one byte. Padding is not part of occupancy.
        for (unsigned tick = 0; tick < 120; ++tick) {
            auto& vacancy = gc.c.buffs[order == 0 ? 0 : 15];  // game fills from the last vacancy
            vacancy.state = 0xAABBCC00u;
            check(!h.run_cleanup(1, gc) && h.all_occupied(1, gc) == before,
                  "steady gear and padded empty rows never cause churn");
        }
        gc.c.buffs[1] = {0, 0, 0xAABBCC00u};
        check(h.run_cleanup(1, gc) && !h.mgr.service_contains(1, 2001),
              "a padded vacancy promotes the banked row");
        check(gc.invariants_ok(), "canaries intact");
    }

    // Case B: No hidden rows available -> 16 visible unsaved rows:
    //  8 with visible timer (3001..3008) + 8 with hidden timer (4001..4008, worn gear/perks).
    //  Must spill a hidden-timer row, specifically the HIGHEST window index among hidden-timer rows!
    {
        SimHarness h;
        h.init_defs(defs, ik, pk);
        GuardedContainer gc;
        gc.populate_other_groups();
        bs::PlayerRecord pr{1, 0x41, 10, gc.addr()};
        h.mgr.sync_players(h.world.addr(), &pr, 1);

        // Place directly in known ascending indices: 0..7 = visible timer 3001..3008, 8..15 = hidden timer 4001..4008
        for (uint32_t i = 0; i < 8; ++i) {
            gc.c.buffs[i] = {++h.next_entity, 3001 + i, 0};
            h.alive_entities.insert(gc.c.buffs[i].entity);
        }
        for (uint32_t i = 0; i < 8; ++i) {
            gc.c.buffs[8 + i] = {++h.next_entity, 4001 + i, 0};
            h.alive_entities.insert(gc.c.buffs[8 + i].entity);
        }

        const bool dirty = h.run_cleanup(1, gc);
        check(dirty, "visible fallback spills 1 row");
        check(gc.c.buffs[15].truly_empty(), "highest-index hideDurationInUi row (slot 15 = 4008) spilled");
        check(h.mgr.service_contains(1, 4008) == 1, "4008 is in bank");
        // Verify slots 0..14 were NOT physically sorted or moved!
        for (uint32_t i = 0; i < 8; ++i) check(gc.c.buffs[i].type == 3001 + i, "incumbent 0..7 stayed at original index");
        for (uint32_t i = 0; i < 7; ++i) check(gc.c.buffs[8 + i].type == 4001 + i, "incumbent 8..14 stayed at original index");
        check(!h.run_cleanup(1, gc), "second pass after fallback spill is no-op");
    }

    // Case C: Display-relevant hidden flags (showAsTag 5001, sameGem 5002, color 5003) beat safely hidden 2001!
    {
        SimHarness h;
        h.init_defs(defs, ik, pk);
        GuardedContainer gc;
        gc.populate_other_groups();
        bs::PlayerRecord pr{1, 0x41, 10, gc.addr()};
        h.mgr.sync_players(h.world.addr(), &pr, 1);

        for (uint32_t i = 0; i < 12; ++i) {
            gc.c.buffs[i] = {++h.next_entity, 1001 + i, 0};
            h.alive_entities.insert(gc.c.buffs[i].entity);
        }
        gc.c.buffs[12] = {++h.next_entity, 2001, 0}; h.alive_entities.insert(gc.c.buffs[12].entity);
        gc.c.buffs[13] = {++h.next_entity, 5001, 0}; h.alive_entities.insert(gc.c.buffs[13].entity);
        gc.c.buffs[14] = {++h.next_entity, 5002, 0}; h.alive_entities.insert(gc.c.buffs[14].entity);
        gc.c.buffs[15] = {++h.next_entity, 5003, 0}; h.alive_entities.insert(gc.c.buffs[15].entity);

        check(h.run_cleanup(1, gc), "spills safely hidden 2001, keeps 5001/5002/5003");
        check(gc.c.buffs[12].truly_empty(), "slot 12 (safely hidden 2001) emptied");
        check(gc.c.buffs[13].type == 5001 && gc.c.buffs[14].type == 5002 && gc.c.buffs[15].type == 5003,
              "tag/gem/color hidden rows kept in window");
        check(h.mgr.service_contains(1, 2001) == 1, "2001 moved to bank");
    }

    // Case D: Unknown definition (not in PolicySnapshot) is protected and never treated as safely hidden!
    {
        SimHarness h;
        h.init_defs(defs, ik, pk);
        GuardedContainer gc;
        gc.populate_other_groups();
        bs::PlayerRecord pr{1, 0x41, 10, gc.addr()};
        h.mgr.sync_players(h.world.addr(), &pr, 1);

        for (uint32_t i = 0; i < 14; ++i) {
            gc.c.buffs[i] = {++h.next_entity, 1001 + i, 0};
            h.alive_entities.insert(gc.c.buffs[i].entity);
        }
        gc.c.buffs[14] = {++h.next_entity, 0xDEADC0DEu, 0}; h.alive_entities.insert(gc.c.buffs[14].entity);  // unknown!
        gc.c.buffs[15] = {++h.next_entity, 4001, 0};        h.alive_entities.insert(gc.c.buffs[15].entity);  // visible unsaved

        check(h.run_cleanup(1, gc), "spills visible unsaved 4001, protects unknown 0xDEADC0DE");
        check(gc.c.buffs[14].type == 0xDEADC0DEu, "unknown definition stays protected in window");
        check(h.mgr.service_contains(1, 4001) == 1, "4001 spilled instead of unknown definition");
        auto edited = make_policy(defs, ik, pk);
        auto& changed = edited->by_id[4001];
        changed.slot = 2;  // no longer a generic Buff, still live in the previous group
        changed.hide_in_ui = true;
        h.mgr.set_policy(edited);
        check(h.run_cleanup(1, gc) && gc.c.buffs[15].type == 4001,
              "group change protects the uncertain row instead of treating it as safely hidden");
    }

    // Case E: Full swap with no holes + saturated protected window (P=16, U=16 -> W=16 + REFUSED_WINDOW) + >16 client keys!
    {
        SimHarness h;
        h.init_defs(defs, ik, pk);
        h.mgr.set_step(50);
        GuardedContainer gc;
        gc.populate_other_groups();
        bs::PlayerRecord pr{1, 0x41, 10, gc.addr()};
        h.mgr.sync_players(h.world.addr(), &pr, 1);

        // Put 16 saved effects -> P=16, U=16 -> W=16, cannot leave a vacancy -> REFUSED_WINDOW!
        for (uint32_t i = 0; i < 16; ++i) check(h.apply(1, gc, 1001 + i) != 0, "apply 16 saved");
        check(!h.run_cleanup(1, gc), "16 protected rows cannot spill (dirty=false)");
        KilnBuffRoomRefusal refs[8]{};
        uint32_t rcnt = 0;
        check(h.mgr.service_take_refusals(refs, 8, &rcnt) == KILN_OK && rcnt == 1, "one REFUSED_WINDOW emitted");
        check(refs[0].what == KILN_BUFF_ROOM_REFUSED_WINDOW && refs[0].player == 1 && refs[0].type == 0 &&
                  refs[0].item == 0 && refs[0].step == 50,
              "REFUSED_WINDOW payload matches contract");
        // Next tick while still saturated does not spam ring.
        h.run_cleanup(1, gc);
        check(h.mgr.service_take_refusals(refs, 8, &rcnt) == KILN_OK && rcnt == 0, "REFUSED_WINDOW rate-limited while saturated");

        // Now add a 17th buff that is a hidden interaction key (6006, class 0 > saved class 2): lands in bank first!
        check(h.apply(1, gc, 6006) != 0, "17th buff (interaction key) lands in bank");
        check(h.mgr.service_contains(1, 6006) == 1, "6006 initially in bank");
        // Cleanup swaps 6006 INTO window replacing one saved row (class 2) with NO holes!
        const auto before_swap = h.all_occupied(1, gc);
        check(h.run_cleanup(1, gc), "full swap brings interaction key 6006 into window");
        check(h.all_occupied(1, gc) == before_swap, "conservation across full swap");
        check(h.mgr.service_contains(1, 6006) == 0, "6006 promoted to window");
        bool found_6006 = false;
        for (const auto& r : gc.c.buffs) if (r.type == 6006) found_6006 = true;
        check(found_6006, "6006 resides in physical window");
        check(!h.run_cleanup(1, gc), "post-swap second cleanup is no-op");

        // Add 17 more interaction keys (total 18 client keys > 16): deterministic winners, no effect dropped!
        for (uint32_t i = 0; i < 17; ++i) check(h.apply(1, gc, 6001 + (i >= 5 ? i + 1 : i)) != 0, "apply >16 client keys");
        const auto before_keys = h.all_occupied(1, gc);
        h.run_cleanup(1, gc);
        check(h.all_occupied(1, gc) == before_keys, "all effects conserved even with >16 client keys");
        check(h.mgr.take_client_key_warnings() == 1, "key overflow reaches the tick log even after saturation");
        h.run_cleanup(1, gc);
        check(!h.mgr.take_client_key_warnings(), "key overflow is reported once per owner");
    }
}

// ---- Test 3: 17, 40, 127, 128, 129 refusal + CanUseBuff read-only + predicates + Remove + cleanup return -----------
void test_capacity_128_refusal_and_lifecycle() {
    std::unordered_set<uint32_t> ik, pk;
    auto defs = standard_defs(ik, pk);
    // Add extra safely-hidden buffs so we have >= 135 distinct BuffTypes.
    for (uint32_t i = 0; i < 50; ++i) {
        FakeBuffType t;
        t.set(2100 + i, 1, 3, false, true);
        defs.push_back(t);
    }

    SimHarness h;
    h.init_defs(defs, ik, pk);
    h.mgr.set_step(100);
    GuardedContainer gc;
    gc.populate_other_groups();
    bs::PlayerRecord pr{3, 0x83, 1, gc.addr()};
    h.mgr.sync_players(h.world.addr(), &pr, 1);

    // Collect 129 distinct BuffType IDs (mix of hidden, visible, saved).
    std::vector<uint32_t> ids;
    for (uint32_t i = 0; i < 10; ++i) ids.push_back(1001 + i);   // 10 saved
    for (uint32_t i = 0; i < 45; ++i) ids.push_back(2001 + i);   // 45 hidden
    for (uint32_t i = 0; i < 50; ++i) ids.push_back(2100 + i);   // 50 hidden
    for (uint32_t i = 0; i < 24; ++i) ids.push_back(3001 + i);   // 24 visible -> total 129!
    check(ids.size() == 129, "129 distinct buff ids prepared");

    // Fill to 127, checking milestones 17, 40, 127.
    for (uint32_t i = 0; i < 127; ++i) {
        check(h.can_use(gc, ids[i]), "CanUseBuff passes before 128");
        const uint32_t eid = h.apply(3, gc, ids[i]);
        check(eid != 0, "apply succeeds up to 127");
        if (i == 16 || i == 39 || i == 126) {
            check(h.last_event_count == i + 1, "AppliedBuffEvent count matches total window+bank");
            h.run_cleanup(3, gc);
            KilnBuffRoomBudget b = make_budget();
            check(h.mgr.service_budget(3, gc.addr(), true, true, &b) == KILN_OK, "budget ok at milestone");
            check(b.used == i + 1 && b.window_used == 15 && b.bank_used == (i + 1) - 15,
                  "window holds 15 (1 vacancy) at 17, 40 and 127");
        }
    }

    // 128th succeeds and fills both stores (16 window + 112 bank).
    check(h.can_use(gc, ids[127]), "CanUseBuff passes at 127/128");
    check(h.apply(3, gc, ids[127]) != 0, "128th buff succeeds");
    check(h.last_event_count == 128, "event count reaches 128");
    h.run_cleanup(3, gc);
    KilnBuffRoomBudget b128 = make_budget();
    check(h.mgr.service_budget(3, gc.addr(), true, true, &b128) == KILN_OK && b128.used == 128 &&
              b128.window_used == 16 && b128.bank_used == 112,
          "128/128 fills 16 window + 112 bank");

    // Every single one of the 128 effects is visible to hasBuff and Lock!
    for (uint32_t i = 0; i < 128; ++i) {
        check(h.has_buff(3, gc, ids[i]), "hasBuff sees all 128 buffs");
        check(h.lock_matches(gc, ids[i]), "Lock/interaction_attempt sees all 128 buffs");
    }

    // Refreshing an existing buff at 128/128 STILL succeeds!
    check(h.can_use(gc, ids[50]), "CanUseBuff allows refresh of banked buff at 128/128");
    check(h.apply(3, gc, ids[50]) != 0, "ApplyBuffCore refreshes banked buff at 128/128");

    // 129th distinct buff is REFUSED by both CanUseBuff and ApplyBuffCore, pushing REFUSED_FULL once (rate-limited)!
    check(!h.can_use(gc, ids[128], 0x5C8011u), "CanUseBuff refuses 129th at 128/128");
    check(!h.can_use(gc, ids[128], 0x5C8011u), "repeated CanUseBuff refusal rate-limited");
    check(h.apply(3, gc, ids[128], false, 0, 0x20000, 1, 0x5C8011u) == 0, "ApplyBuffCore refuses 129th at 128/128");

    KilnBuffRoomRefusal refs[8]{};
    uint32_t rcnt = 0;
    check(h.mgr.service_take_refusals(refs, 8, &rcnt) == KILN_OK && rcnt == 1, "rate-limited to 1 REFUSED_FULL");
    check(refs[0].what == KILN_BUFF_ROOM_REFUSED_FULL && refs[0].player == 3 && refs[0].item == 0x5C8011u &&
              refs[0].type == ids[128] && refs[0].step == 100,
          "REFUSED_FULL carries player, item, type and step");

    h.mgr.set_step(4100);
    check(!h.can_use(gc, ids[128], 0x5C8011u) &&
              h.mgr.service_take_refusals(refs, 8, &rcnt) == KILN_OK && rcnt == 1,
          "an identical refusal can reach the minute limiter again after the original step");

    // Check service_rows count-only & short-buffer contracts!
    uint32_t total_rows = 0;
    check(h.mgr.service_rows(3, true, nullptr, 0, &total_rows) == KILN_OK && total_rows == 112,
          "rows(cap=0) reports exact 112 bank rows");
    KilnBuffRoomRow short_buf[10]{};
    uint32_t short_cnt = 0;
    check(h.mgr.service_rows(3, true, short_buf, 10, &short_cnt) == KILN_OK && short_cnt == 112,
          "short buffer fills 10 and reports full count 112 with KILN_OK");
    for (uint32_t i = 0; i < 10; ++i) {
        check(short_buf[i].index == 16 + i && short_buf[i].entity != 0 && short_buf[i].type != 0,
              "short buffer entries have ascending indices 16..25");
    }

    // Remove a banked buff: marks cleansed (+8=1), excluded from service_contains, still visible to hasBuff/Lock until cleanup!
    const uint32_t banked_id = short_buf[0].type;
    check(h.mgr.service_contains(3, banked_id) == 1, "banked buff initially live in contains()");
    check(h.remove(gc, banked_id), "Remove returns true for banked buff");
    check(h.mgr.service_contains(3, banked_id) == 0, "contains() excludes pending-cleanse bank row");
    check(h.has_buff(3, gc, banked_id), "hasBuff preserves stock pending-cleanse membership");
    check(h.lock_matches(gc, banked_id), "Lock preserves stock pending-cleanse membership");
    // Cleanup destroys it and shrinks count to 127 (15 window + 112 bank -> wait: 16 window -> 15 window + 112 bank? No, 127 total = 15 window + 112 bank!).
    check(h.run_cleanup(3, gc), "cleanup clears removed bank row and creates window vacancy at 127");
    check(!h.has_buff(3, gc, banked_id), "removed banked buff gone after cleanup");
    KilnBuffRoomBudget b127 = make_budget();
    check(h.mgr.service_budget(3, gc.addr(), true, true, &b127) == KILN_OK && b127.used == 127 && b127.window_used == 15,
          "after removing 1 at 128, budget is 127 with 15 in window");

    // Clear all 127 buffs -> bank returns to empty (hwm=0, bank_active=false)!
    for (uint32_t i = 0; i < 128; ++i) h.remove(gc, ids[i]);
    check(h.run_cleanup(3, gc), "cleanup clears all remaining buffs");
    KilnBuffRoomBudget b0 = make_budget();
    check(h.mgr.service_budget(3, gc.addr(), true, true, &b0) == KILN_OK && b0.used == 0 && b0.window_used == 0 &&
              b0.bank_used == 0,
          "all 128 cleared cleanly");
    check(h.mgr.service_rows(3, true, nullptr, 0, &total_rows) == KILN_OK && total_rows == 0, "bank hwm shrunk to 0");
    check(gc.invariants_ok(), "canaries and other groups untouched after 0->128->0");
}

// ---- Test 4: Forced replace, timeout re-entry, ResetTime, Invalid, failed spawn, nested provisional ----------------
void test_reentry_forced_provisional_and_policies() {
    std::unordered_set<uint32_t> ik, pk;
    auto defs = standard_defs(ik, pk);
    SimHarness h;
    h.init_defs(defs, ik, pk);
    GuardedContainer gc;
    gc.populate_other_groups();
    bs::PlayerRecord pr{2, 0x42, 1, gc.addr()};
    h.mgr.sync_players(h.world.addr(), &pr, 1);

    // Fill 16 saved + 2 banked hidden (2001, 2002) + 8001 (Invalid) + 8002 (ResetTime)
    for (uint32_t i = 0; i < 16; ++i) check(h.apply(2, gc, 1001 + i) != 0, "fill 16 saved");
    const uint32_t e2001 = h.apply(2, gc, 2001);
    const uint32_t e2002 = h.apply(2, gc, 2002);
    const uint32_t e8001 = h.apply(2, gc, 8001);
    const uint32_t e8002 = h.apply(2, gc, 8002);
    check(e2001 && e2002 && e8001 && e8002, "banked buffs created");

    // Policy Invalid (8001): CanUseBuff rejects, ApplyBuffCore rejects!
    uint32_t old_e = 0;
    check(!h.can_use(gc, 8001, 0, &old_e) && old_e == e8001, "CanUseBuff reads banked entity and rejects Invalid policy");
    check(h.apply(2, gc, 8001) == 0, "ApplyBuffCore rejects Invalid policy on banked buff");

    // Policy ResetTime (8002): keeps same entity!
    check(h.apply(2, gc, 8002) == e8002, "ResetTime keeps exact same entity in bank");

    // Forced miss: never falls back to a free row and never records REFUSED_FULL!
    check(h.apply(2, gc, 2003, true, 0x999999u) == 0, "forced miss fails");
    KilnBuffRoomRefusal refs[4]{};
    uint32_t rcnt = 0;
    check(h.mgr.service_take_refusals(refs, 4, &rcnt) == KILN_OK && rcnt == 0, "forced miss emits no refusal");

    // Same-type match in bank wins even when a physical hole exists!
    h.remove(gc, 1001);
    h.run_cleanup(2, gc);  // hole opened in window, 8001/8002 promoted or 2001 stays in bank
    // Make sure 2002 is in bank, then open a physical hole directly without running cleanup yet
    check(h.mgr.service_contains(2, 2002) == 1, "2002 still in bank");
    gc.c.buffs[0].clear();  // physical hole!
    const uint32_t e2002_ref = h.apply(2, gc, 2002);
    check(e2002_ref != 0 && e2002_ref != e2002, "banked 2002 refreshed in place");
    check(gc.c.buffs[0].truly_empty(), "physical hole was NOT used to duplicate banked 2002");

    // Timeout helper 0x5e590 re-entry from INSIDE bank cleanup loop:
    //  2001 expires -> forced same-group follow-up to 2010 in place!
    //  2002 expires -> non-same-group follow-up (or remove) + re-entry into bank lookup!
    h.expired_entities.insert(e2001);
    h.timeout_followup[2001] = 2010;
    h.run_cleanup(2, gc);
    check(!h.has_buff(2, gc, 2001) && h.has_buff(2, gc, 2010), "timeout follow-up inside bank loop replaced 2001 -> 2010");

    // Nested re-entry during ApplyBuffCore: outer borrows a provisional bank row (rsp=0x20000),
    // nested call (rsp=0x1F000 < 0x20000) MUST get a DIFFERENT bank row!
    // First fill window to 16 so both allocate in bank.
    for (uint32_t i = 0; i < 16; ++i)
        if (!gc.c.buffs[i].occupied()) {
            gc.c.buffs[i] = {++h.next_entity, 1020 + i, 0};
            h.alive_entities.insert(gc.c.buffs[i].entity);
        }
    uint32_t nested_eid = 0;
    const uint32_t outer_eid = h.apply(2, gc, 2030, false, 0, 0x20000, 1, 0, [&]() {
        nested_eid = h.apply(2, gc, 2031, false, 0, 0x1F000, 1);
    });
    check(outer_eid != 0 && nested_eid != 0 && outer_eid != nested_eid, "nested ApplyBuffCore both succeed");
    check(h.has_buff(2, gc, 2030) && h.has_buff(2, gc, 2031), "provisional guard kept outer and nested in distinct bank rows");

    // Failed spawn leaves entity==0; subsequent sibling call (same rsp=0x20000) reconciles and reuses!
    h.fail_next_spawn = true;
    check(h.apply(2, gc, 2032, false, 0, 0x20000, 1) == 0, "failed spawn returns 0");
    check(h.apply(2, gc, 2033, false, 0, 0x20000, 1) != 0, "sibling call reconciles failed provisional slot");
    check(gc.invariants_ok(), "canaries intact after re-entry and failed spawn");
}

// ---- Test 5: Capture selection before placement, 16/17/40 saved, cleansed/missing skips, nesting & errors ----------
void test_capture_selection() {
    std::unordered_set<uint32_t> ik, pk;
    auto defs = standard_defs(ik, pk);
    SimHarness h;
    h.init_defs(defs, ik, pk);
    h.mgr.set_step(200);
    GuardedContainer gc;
    gc.populate_other_groups();
    bs::PlayerRecord pr{4, 0x44, 1, gc.addr()};
    h.mgr.sync_players(h.world.addr(), &pr, 1);

    // DESIGN.md Counterexample: 15 hidden unsaved gear rows (2001..2015) + 2 saved effects (1001, 1002) BEFORE cleanup!
    // 1001 lands in slot 0 (physical), 1002 lands in bank[0]. Capture must capture BOTH 1001 and 1002!
    for (uint32_t i = 0; i < 15; ++i) check(h.apply(4, gc, 2001 + i) != 0, "15 hidden gear buffs");
    check(h.apply(4, gc, 1001) != 0, "1st saved buff in window");
    check(h.apply(4, gc, 1002) != 0, "2nd saved buff in bank before cleanup");
    check(h.mgr.service_contains(4, 1002) == 1, "1002 is in bank before cleanup");

    bs::CaptureOutcome co{};
    const auto cap2 = h.run_capture(4, gc, 0, &co);
    check(co.redirect && co.saved_total == 2 && co.saved_over == 0, "capture redirects to scratch with both saved buffs");
    check(cap2.size() == 2 && std::find(cap2.begin(), cap2.end(), 1001u) != cap2.end() &&
              std::find(cap2.begin(), cap2.end(), 1002u) != cap2.end(),
          "both 1001 and banked 1002 captured before cleanup");

    // A guarded read failure must not turn the resident into a vacancy for a different saved effect.
    auto mem = bs::default_memory_ops();
    uintptr_t keys_header = h.collection.addr() + 8;
    mem.user = &keys_header;
    mem.read = [](uintptr_t src, void* dst, size_t bytes, void* ctx) {
        if (src == *static_cast<uintptr_t*>(ctx)) return false;
        return bs::default_memory_ops().read(src, dst, bytes, nullptr);
    };
    bool failed = false;
    check(!bs::capture_type_is_saved(h.collection.addr(), 1001, h.layout, mem, &failed) && failed,
          "unreadable key index is a capture fault, not an unsaved type");

    std::array<uint32_t, 4> handles{0, 0, 0, 0x144};
    h.mgr.set_player_records(reinterpret_cast<uintptr_t>(handles.data()), sizeof(uint32_t), 4);
    bs::CaptureOutcome replaced{};
    const auto fresh = h.run_capture(4, gc, 0, &replaced);
    check(!replaced.redirect && fresh.size() == 1 && fresh[0] == 1001,
          "a capture before the next scan cannot import the previous connection's saved effects");
    h.mgr.set_player_records(0, 0, 0);

    // Food capture failure -> must NOT redirect!
    bs::CaptureOutcome co_err{};
    const auto cap_err = h.run_capture(4, gc, 0x27, &co_err);
    check(!co_err.redirect && cap_err.empty(), "food capture failure preserves stock path");

    // Nested capture on same owner -> nested_fault, preserves stock!
    bs::CaptureOutcome co_outer{}, co_nested{};
    h.run_capture(4, gc, 0, &co_outer, 0, 0x20000, 1, /*finish_after=*/false);
    check(co_outer.redirect, "outer capture active");
    h.run_capture(4, gc, 0, &co_nested, 0, 0x1F000, 1, /*finish_after=*/false);
    check(!co_nested.redirect && co_nested.nested_fault, "nested capture refused and keeps stock cursor");
    h.mgr.on_capture_after(h.world.addr(), 4, 0x1F000);

    h.run_capture(4, gc, 0, &co_nested, 0, 0x1E000, 1, false);
    check(!co_nested.redirect && co_nested.nested_fault, "nested After must not release the outer save scratch");
    h.mgr.on_capture_after(h.world.addr(), 4, 0x20000);

    // Cleansed saved buff in bank is skipped; unknown/missing type in bank is skipped; 40 saved -> exactly 16 captured + 1 REFUSED_SAVED!
    for (uint32_t i = 2; i < 40; ++i) check(h.apply(4, gc, 1001 + i) != 0, "apply saved buffs up to 40");
    // Mark 1003 cleansed -> excluded from capture (still 39 eligible > 16)
    h.remove(gc, 1003);
    bs::CaptureOutcome co40{};
    const auto cap40 = h.run_capture(4, gc, 0, &co40);
    check(co40.redirect && cap40.size() == 16 && co40.saved_total == 39 && co40.saved_over == 23,
          "40 saved (1 cleansed = 39 eligible) captures exactly 16 and reports 23 over");
    check(std::find(cap40.begin(), cap40.end(), 1003u) == cap40.end(), "cleansed saved buff omitted from capture");

    KilnBuffRoomRefusal refs[8]{};
    uint32_t rcnt = 0;
    check(h.mgr.service_take_refusals(refs, 8, &rcnt) == KILN_OK && rcnt == 1, "one REFUSED_SAVED queued");
    check(refs[0].what == KILN_BUFF_ROOM_REFUSED_SAVED && refs[0].player == 4 && refs[0].item == 0 &&
              refs[0].type == co40.first_omitted_saved && refs[0].type != 0,
          "REFUSED_SAVED reports first omitted saved type");
    // Second capture in same session does NOT re-emit REFUSED_SAVED!
    h.run_capture(4, gc, 0, &co40);
    check(h.mgr.service_take_refusals(refs, 8, &rcnt) == KILN_OK && rcnt == 0, "REFUSED_SAVED emitted once per session");

    // Capture when bank has ONLY unsaved buffs -> no redirect needed!
    GuardedContainer gc2;
    gc2.populate_other_groups();
    bs::PlayerRecord prs[2] = {{4, 0x44, 1, gc.addr()}, {5, 0x45, 1, gc2.addr()}};
    h.mgr.sync_players(h.world.addr(), prs, 2);
    for (uint32_t i = 0; i < 20; ++i) check(h.apply(5, gc2, 2001 + i) != 0, "20 unsaved buffs");
    bs::CaptureOutcome co_unsaved{};
    const auto cap_unsaved = h.run_capture(5, gc2, 0, &co_unsaved);
    check(!co_unsaved.redirect && cap_unsaved.empty(), "no eligible bank rows -> stock cursor untouched");
}

// ---- Test 6: Owner lifecycle (reuse, chunk move, stale binding, world teardown, inactive reasons, ring wrap) ------
void test_lifecycle_safety_and_contracts() {
    std::unordered_set<uint32_t> ik, pk;
    auto defs = standard_defs(ik, pk);
    SimHarness h;
    h.init_defs(defs, ik, pk);

    GuardedContainer gc1, gc1_moved, gc2;
    gc1.populate_other_groups();
    gc1_moved.populate_other_groups();
    gc2.populate_other_groups();

    bs::PlayerRecord p1{1, 0x101, 5, gc1.addr()};
    h.mgr.sync_players(h.world.addr(), &p1, 1);
    for (uint32_t i = 0; i < 20; ++i) check(h.apply(1, gc1, 2001 + i) != 0, "player 1 gets 20 buffs");
    check(h.mgr.service_contains(1, 2017) == 1, "player 1 has banked 2017");

    // ECS chunk move: container address changes from gc1 -> gc1_moved for the SAME incarnation (handle 0x101, step 5)!
    gc1_moved.c = gc1.c;
    gc1_moved.baseline = gc1.baseline;
    bs::PlayerRecord p1_moved{1, 0x101, 5, gc1_moved.addr()};
    h.mgr.sync_players(h.world.addr(), &p1_moved, 1);
    check(!h.mgr.bank_has_type_raw(gc1.addr(), 2017), "old container address no longer maps to player 1");
    check(h.mgr.bank_has_type_raw(gc1_moved.addr(), 2017), "moved container address maps to player 1's bank");

    // Stale binding: blocks new bank writes while still servicing reads/removals until recovered!
    h.mgr.mark_binding_stale(1);
    check(h.mgr.service_contains(1, 2017) == 1, "stale binding keeps existing bank rows readable");
    // Recover via sync_players
    h.mgr.sync_players(h.world.addr(), &p1_moved, 1);

    // The connection handle changes in the fixed server record before the next player scan.
    uint32_t handle = 0x101;
    h.mgr.set_player_records(reinterpret_cast<uintptr_t>(&handle), sizeof handle, 1);
    check(h.mgr.service_contains(1, 2017) == 1, "same generation retains bank");
    handle = 0x201;
    check(!h.mgr.bank_has_type_raw(gc1_moved.addr(), 2017) && !h.mgr.service_contains(1, 2017),
          "the new occupant cannot see the previous bank before Pre");
    check(!h.mgr.bind_on_job(h.world.storage_addr(), 2, gc2.addr()), "no bank outside the live player directory");
    h.mgr.bind_on_job(h.world.storage_addr(), 1, gc2.addr());
    check(!h.mgr.service_contains(1, 2017), "same-step rebind starts empty");
    h.mgr.set_player_records(0, 0, 0);

    // Player 1 disconnects and NEW player joins in the EXACT same entity slot 1 with NEW handle 0x201!
    bs::PlayerRecord p1_new{1, 0x201, 99, gc2.addr()};
    h.mgr.sync_players(h.world.addr(), &p1_new, 1);
    check(h.mgr.service_contains(1, 2017) == 0, "entity reuse with new handle retires old bank immediately");
    KilnBuffRoomBudget bnew = make_budget();
    check(h.mgr.service_budget(1, gc2.addr(), true, true, &bnew) == KILN_OK && bnew.used == 0 && bnew.bank_used == 0,
          "new player in reused slot starts with empty bank");

    // Inactive states: config off, bad data policy, no server world (joined client), and stock-16 refusal diagnostics!
    h.mgr.set_active(false, KILN_BUFF_ROOM_REASON_CONFIG);
    for (uint32_t i = 0; i < 16; ++i) check(h.apply(1, gc2, 2001 + i) != 0, "stock 16 fill when off");
    check(!h.can_use(gc2, 2017, 0x777u), "17th refused at 16 when off");
    KilnBuffRoomRefusal refs[4]{};
    uint32_t rcnt = 0;
    check(h.mgr.service_take_refusals(refs, 4, &rcnt) == KILN_OK && rcnt == 1 && refs[0].type == 2017 &&
              refs[0].item == 0x777u && refs[0].what == KILN_BUFF_ROOM_REFUSED_FULL,
          "stock-16 refusal diagnosed when expandedRoom is off");

    KilnBuffRoomBudget boff = make_budget();
    check(h.mgr.service_budget(1, gc2.addr(), true, true, &boff) == KILN_OK && boff.active == 0 &&
              boff.reason == KILN_BUFF_ROOM_REASON_CONFIG && boff.capacity == 16 && boff.window_used == 16 &&
              boff.bank_used == 0,
          "budget reports active=0, reason=CONFIG, capacity=16");
    check(h.mgr.service_rows(1, true, nullptr, 0, &rcnt) == KILN_ERR_UNAVAILABLE, "rows returns UNAVAILABLE when off");
    check(h.mgr.service_contains(1, 2001) == 0, "contains returns 0 (never negative) when off");

    // Remote client (no server world)
    KilnBuffRoomBudget brem = make_budget();
    check(h.mgr.service_budget(1, 0, false, false, &brem) == KILN_OK && brem.active == 0 &&
              brem.reason == KILN_BUFF_ROOM_REASON_WORLD && brem.capacity == 16,
          "joined client budget reports REASON_WORLD");

    // Invalid policy snapshot -> REASON_DATA
    h.mgr.set_active(true);
    h.mgr.set_policy(make_policy(defs, ik, pk, false));
    KilnBuffRoomBudget bdata = make_budget();
    check(h.mgr.service_budget(1, gc2.addr(), true, true, &bdata) == KILN_OK && bdata.active == 0 &&
              bdata.reason == KILN_BUFF_ROOM_REASON_DATA && bdata.capacity == 16,
          "invalid policy keeps feature inactive with REASON_DATA");

    // Argument validation
    KilnBuffRoomBudget bsmall = make_budget(4);
    check(h.mgr.service_budget(1, gc2.addr(), true, true, &bsmall) == KILN_ERR_INVALID_ARGUMENT, "short budget size rejected");
    check(h.mgr.service_budget(1, gc2.addr(), true, true, nullptr) == KILN_ERR_INVALID_ARGUMENT, "null budget rejected");
    check(h.mgr.service_rows(1, true, nullptr, 4, &rcnt) == KILN_ERR_INVALID_ARGUMENT, "null out with cap>0 rejected");
    check(h.mgr.service_rows(1, true, nullptr, 0, nullptr) == KILN_ERR_INVALID_ARGUMENT, "null count rejected");
    check(h.mgr.service_take_refusals(nullptr, 4, &rcnt) == KILN_ERR_INVALID_ARGUMENT, "null refusal out with cap>0 rejected");

    // RefusalRing 64-entry wraparound: push 80, newest 64 (16..79) kept in FIFO order!
    bs::RefusalRing ring;
    for (uint32_t i = 0; i < 80; ++i) ring.push({i, 1, 0, 1000 + i, KILN_BUFF_ROOM_REFUSED_FULL});
    check(ring.size() == 64, "ring capped at 64");
    KilnBuffRoomRefusal drained[70]{};
    uint32_t got = 0;
    check(ring.take(drained, 10, &got) == KILN_OK && got == 10 && drained[0].step == 16 && drained[9].step == 25,
          "partial drain takes oldest 10 of newest 64");
    check(ring.take(drained, 70, &got) == KILN_OK && got == 54 && drained[0].step == 26 && drained[53].step == 79,
          "second drain takes remaining 54 in order");
    check(ring.size() == 0, "ring empty after drain");

    // World teardown clears everything.
    h.mgr.end_world();
    check(h.mgr.server_world() == 0 && h.mgr.find_by_entity(1) == nullptr, "end_world retires all owners");
}

// ---- Test 7: Failed guarded write during placement rolls back atomically -------------------------------------------
// ---- The player scan alone (sync_players): a new handle in a reused entity slot, and a player who leaves the list -----
// No server record and no bind_on_job in between: the scan itself must retire the old bank in both cases.
void test_sync_players_alone_retires() {
    std::unordered_set<uint32_t> ik, pk;
    auto defs = standard_defs(ik, pk);
    SimHarness h;
    h.init_defs(defs, ik, pk);

    GuardedContainer gc1, gc2, gc3;
    gc1.populate_other_groups();
    gc2.populate_other_groups();
    gc3.populate_other_groups();

    bs::PlayerRecord p1{1, 0x101, 5, gc1.addr()};
    h.mgr.sync_players(h.world.addr(), &p1, 1);
    for (uint32_t i = 0; i < 20; ++i) check(h.apply(1, gc1, 2001 + i) != 0, "scan alone: player 1 gets 20 buffs");
    check(h.mgr.service_contains(1, 2017) == 1, "scan alone: player 1 has banked 2017");

    // Player 1 leaves and a new player gets entity 1 with a new handle: the next scan is the first to see it.
    bs::PlayerRecord p1_new{1, 0x201, 99, gc2.addr()};
    h.mgr.sync_players(h.world.addr(), &p1_new, 1);
    check(h.mgr.service_contains(1, 2017) == 0 && !h.mgr.bank_has_type_raw(gc1.addr(), 2017),
          "scan alone: a new handle in entity 1 retires the old bank");
    KilnBuffRoomBudget b = make_budget();
    check(h.mgr.service_budget(1, gc2.addr(), true, true, &b) == KILN_OK && b.used == 0 && b.bank_used == 0,
          "scan alone: the new player in entity 1 starts with an empty bank");

    // A second player banks buffs, then leaves the list while player 1 stays.
    bs::PlayerRecord both[2] = {p1_new, {2, 0x302, 7, gc3.addr()}};
    h.mgr.sync_players(h.world.addr(), both, 2);
    for (uint32_t i = 0; i < 20; ++i) check(h.apply(2, gc3, 2001 + i) != 0, "scan alone: player 2 gets 20 buffs");
    check(h.mgr.service_contains(2, 2017) == 1, "scan alone: player 2 has banked 2017");
    h.mgr.sync_players(h.world.addr(), &p1_new, 1);
    check(h.mgr.service_contains(2, 2017) == 0 && !h.mgr.bank_has_type_raw(gc3.addr(), 2017),
          "scan alone: a player who leaves the list has the bank retired");
    KilnBuffRoomBudget b1 = make_budget();
    check(h.mgr.service_budget(1, gc2.addr(), true, true, &b1) == KILN_OK, "scan alone: the player who stays keeps the room");
}

void test_failed_write_rollback() {
    struct FailWriteCtx {
        bool fail_write = false;
    } ctx;

    MemoryOps mem{};
    mem.user = &ctx;
    mem.read = [](uintptr_t src, void* dst, size_t n, void*) -> bool {
        std::memcpy(dst, reinterpret_cast<const void*>(src), n);
        return true;
    };
    mem.write = [](uintptr_t dst, const void* src, size_t n, void* u) -> bool {
        if (static_cast<FailWriteCtx*>(u)->fail_write) return false;
        std::memcpy(reinterpret_cast<void*>(dst), src, n);
        return true;
    };

    std::unordered_set<uint32_t> ik, pk;
    auto defs = standard_defs(ik, pk);
    bs::Layout l = stock_layout();
    bs::Manager mgr(l, mem);
    FakeWorld w{};
    mgr.set_policy(make_policy(defs, ik, pk, true));
    mgr.begin_world(w.addr(), w.storage_addr());
    mgr.set_active(true);

    GuardedContainer gc;
    gc.populate_other_groups();
    bs::PlayerRecord pr{1, 0x41, 1, gc.addr()};
    mgr.sync_players(w.addr(), &pr, 1);

    for (uint32_t i = 0; i < 15; ++i) gc.c.buffs[i] = {100 + i, 1001 + i, 0};
    gc.c.buffs[15] = {115, 2001, 0};

    ctx.fail_write = true;
    const bs::CleanupOutcome co = mgr.on_cleanup_exit(w.storage_addr(), 1, gc.addr(),
                                                      reinterpret_cast<uintptr_t>(gc.c.buffs + 16));
    check(!co.dirty_window, "failed window write does not claim dirty");
    check(gc.c.buffs[15].entity == 115 && gc.c.buffs[15].type == 2001, "window unchanged on failed write");
    check(mgr.service_contains(1, 2001) == 0, "bank rolled back on failed window write (no duplicate)");
}

// ---- Test 8: Concurrent disjoint owners + refusal ring reader (TSan) -----------------------------------------------
void test_concurrent_disjoint_owners() {
    std::unordered_set<uint32_t> ik, pk;
    auto defs = standard_defs(ik, pk);
    bs::Layout l = stock_layout();
    bs::Manager mgr(l);
    FakeWorld w{};
    mgr.set_policy(make_policy(defs, ik, pk, true));
    mgr.begin_world(w.addr(), w.storage_addr());
    mgr.set_active(true);

    constexpr uint32_t kPlayers = 4;
    std::array<GuardedContainer, kPlayers> gcs;
    std::array<bs::PlayerRecord, kPlayers> prs;
    for (uint32_t p = 0; p < kPlayers; ++p) {
        gcs[p].populate_other_groups();
        prs[p] = {p + 1, 0x100 + p, 1, gcs[p].addr()};
    }
    mgr.sync_players(w.addr(), prs.data(), kPlayers);

    std::atomic<bool> stop_reader{false};
    std::thread reader([&]() {
        KilnBuffRoomRefusal buf[16]{};
        uint32_t cnt = 0;
        while (!stop_reader.load(std::memory_order_acquire)) {
            mgr.service_take_refusals(buf, 16, &cnt);
        }
    });

    std::vector<std::thread> workers;
    for (uint32_t p = 0; p < kPlayers; ++p) {
        workers.emplace_back([&, p]() {
            const uint32_t pid = p + 1;
            GuardedContainer& gc = gcs[p];
            uint32_t next_e = 50000 + p * 1000;
            for (int iter = 0; iter < 5; ++iter) {
                for (uint32_t i = 0; i < 30; ++i) {
                    const FakeBuffType& t = defs[i];
                    const bs::LookupOutcome lo = mgr.on_find_slot(w.storage_addr(), pid, gc.addr(), t.addr(), false, 0,
                                                                  false, 0x20000, pid + 1);
                    bs::FindSlotResult res = (lo.action == bs::LookupAction::Handled)
                                                 ? lo.result
                                                 : stock_find_slot(&gc.c, &t, false, 0);
                    if (res.status == 0 && res.slot) {
                        res.slot->entity = ++next_e;
                        res.slot->type = t.id();
                        res.slot->state = 0;
                    }
                }
                const bs::CleanupOutcome co1 = mgr.on_cleanup_exit(w.storage_addr(), pid, gc.addr(),
                                                                   reinterpret_cast<uintptr_t>(gc.c.buffs + 16));
                if (co1.jump_to_bank) {
                    mgr.on_cleanup_exit(w.storage_addr(), pid, gc.addr(),
                                        reinterpret_cast<uintptr_t>(co1.bank_ptr + co1.bank_count));
                }
                // Check predicates concurrently
                (void)mgr.bank_has_type_raw(gc.addr(), defs[25].id());
                (void)mgr.count_bank_nonzero_types(gc.addr());
            }
            check(gc.invariants_ok(), "concurrent player canaries intact");
        });
    }
    for (auto& th : workers) th.join();
    stop_reader.store(true, std::memory_order_release);
    reader.join();

    // Verify all 4 players kept independent banks of 30 total effects each.
    for (uint32_t p = 0; p < kPlayers; ++p) {
        KilnBuffRoomBudget b = make_budget();
        check(mgr.service_budget(p + 1, gcs[p].addr(), true, true, &b) == KILN_OK && b.used == 30,
              "each concurrent player has independent 30 buffs");
    }
}

// ---- Test 9: MidAdapter register-level verification for the first 8 hooks (sentinels, RIP, asleep/active) ---------
void test_mid_adapter_first_eight() {
    std::unordered_set<uint32_t> ik, pk;
    auto defs = standard_defs(ik, pk);
    bs::Layout l = stock_layout();
    bs::Manager mgr(l);
    FakeWorld w{};
    mgr.set_policy(make_policy(defs, ik, pk, true));
    mgr.begin_world(w.addr(), w.storage_addr());

    bs::HookSites sites{};
    sites.apply_find_call = 0x1401611efull;
    sites.canuse_find_call = 0x1401638e5ull;
    sites.consume_ret = 0x140077141ull;
    sites.canuse_ret_a = 0x1400b4d1cull;
    sites.canuse_ret_b = 0x1400b5cf1ull;
    sites.remove_mid = 0x14005e4e0ull;
    sites.update_exit = 0x14005f3f4ull;
    sites.update_body = 0x14005f380ull;
    sites.applied_event = 0x14016bc92ull;
    sites.has_mid = 0x14018b7b0ull;
    sites.has_hit = 0x14018b84full;
    sites.lock_mid = 0x1400a5642ull;
    sites.lock_hit = 0x1400a56b1ull;
    sites.attempt_mid = 0x1400a6b1cull;
    sites.attempt_hit = 0x1400a6d5dull;
    sites.capture_mid = 0x14073242eull;
    sites.apply_ctx_off = 0x40;
    sites.canuse_ret_off = 0x58;
    sites.canuse_ctx_off = 0x88;
    sites.update_cont_off = 0x30;
    sites.update_ctx_off = 0x40;
    sites.event_count_off = 0x10;
    sites.has_vm_ctx_off = 0x30;
    sites.capture_cont_off = 0xa0;
    sites.capture_status_off = 0xb0;
    sites.capture_reg_off = 0x90;
    KilnBuildInfo build{};
    build.hooks_enabled = 1;
    check(!sites.valid_all(build), "an unverified build with matching signatures stays at stock capacity");
    build.verified = 1;
    check(sites.valid_all(build), "verified profile with all nine hooks");
    build.hooks_enabled = 0;
    check(!sites.valid_all(build), "safe idle cannot install hooks");

    struct FakeEnv {
        uintptr_t storage = 0;
        uint32_t entity = 1;
        uint32_t tid = 77;
    } fenv{w.storage_addr(), 1, 77};
    bs::AdapterEnv env{
        [](uintptr_t, void* u) -> uintptr_t { return static_cast<FakeEnv*>(u)->storage; },
        [](uintptr_t, void* u) -> uint32_t { return static_cast<FakeEnv*>(u)->entity; },
        [](void* u) -> uint32_t { return static_cast<FakeEnv*>(u)->tid; },
        &fenv,
    };
    bs::MidAdapter adapter(mgr, sites, env);

    GuardedContainer gc;
    gc.populate_other_groups();
    bs::PlayerRecord pr{1, 0xA1, 1, gc.addr()};
    mgr.sync_players(w.addr(), &pr, 1);

    // Fill 16 saved buffs in physical window.
    for (uint32_t i = 0; i < 16; ++i) gc.c.buffs[i] = {300 + i, 1001 + i, 0};

    // Synthetic stack & job context.
    uintptr_t fake_job = 0xCAFE0001ull;
    uintptr_t fake_prog_ctx = reinterpret_cast<uintptr_t>(&fake_job);
    alignas(16) uint8_t stack[0x120]{};
    auto set_stack_u64 = [&](size_t off, uintptr_t v) { std::memcpy(stack + off, &v, sizeof v); };
    set_stack_u64(0x40, fake_prog_ctx);
    set_stack_u64(0x30, gc.addr());
    set_stack_u64(0x58, sites.canuse_ret_a);
    set_stack_u64(0x88, fake_prog_ctx);

    auto make_sentinels = [&](uintptr_t rip) {
        KilnRegisters r{};
        for (int k = 0; k < 16; ++k) r.xmm0.bytes[k] = static_cast<uint8_t>(0xA0 + k);
        r.rflags = 0x246u;
        r.r15 = 0x1515151515151500ull;
        r.r14 = 1u;
        r.r13 = 0x1313131313131300ull;
        r.r12 = 0x1212121212121212ull;
        r.r11 = 0x1111111111111111ull;
        r.r10 = 0x1010101010101010ull;
        r.r9 = 0x0909090909090909ull;
        r.r8 = 0x0808080808080800ull;
        r.rdi = 0xDDDDDDDDDDDDDDDDull;
        r.rsi = 0x5151515151515151ull;
        r.rdx = 0xD2D2D2D2D2D2D2D2ull;
        r.rcx = 0xC1C1C1C1C1C1C1C1ull;
        r.rbx = 0xB1B1B1B1B1B1B1B1ull;
        r.rax = 0xA1A1A1A1A1A1A1A1ull;
        r.rbp = 0;
        r.rsp = reinterpret_cast<uintptr_t>(stack);
        r.rip = rip;
        return r;
    };

    const FakeBuffType& b2001 = *std::find_if(defs.begin(), defs.end(), [](const FakeBuffType& t) { return t.id() == 2001; });
    struct { uint32_t old_type; uint8_t has_old; uint8_t pad[3]; } opt_none{0, 0, {}};
    bs::FindSlotResult out16{};

    // Asleep (REASON_NOT_READY): Hook 1 & 2 are 100% no-op (no RIP skip, no refusals).
    mgr.set_active(false, KILN_BUFF_ROOM_REASON_NOT_READY);
    {
        KilnRegisters r = make_sentinels(sites.apply_find_call);
        r.rcx = reinterpret_cast<uintptr_t>(&out16);
        r.rdx = gc.addr();
        r.r8 = b2001.addr();
        r.r9 = reinterpret_cast<uintptr_t>(&opt_none);
        const KilnRegisters before = r;
        adapter.on_apply_find_call(&r);
        check(std::memcmp(&r, &before, sizeof r) == 0, "asleep ApplyFindCall leaves all registers untouched");
        KilnBuffRoomRefusal refs[4]{};
        uint32_t rcnt = 0;
        check(mgr.service_take_refusals(refs, 4, &rcnt) == KILN_OK && rcnt == 0, "asleep ApplyFindCall emits 0 refusals");
    }

    mgr.set_active(false, KILN_BUFF_ROOM_REASON_CONFIG);
    {
        alignas(16) uint8_t caller[0x600]{};
        const uintptr_t frame = reinterpret_cast<uintptr_t>(caller) + 0x50;
        uint32_t item_a = 0xff24634f, item_b = 0xabcde012, consumed = 0x12345678;
        std::memcpy(caller + 0x50 - 0x28, &item_b, 4);
        std::memcpy(caller + 0x50 + 0x530, &consumed, 4);
        std::memcpy(caller + 0x50 + 0x548, &sites.consume_ret, 8);
        set_stack_u64(0x70, reinterpret_cast<uintptr_t>(&item_a));
        set_stack_u64(0x68, frame);
        for (uint32_t expected : {item_a, item_b, consumed}) {
            const bool apply = expected == consumed;
            set_stack_u64(0x58, expected == item_b ? sites.canuse_ret_b : sites.canuse_ret_a);
            auto r = make_sentinels(apply ? sites.apply_find_call : sites.canuse_find_call);
            r.rbp = frame;
            r.rcx = reinterpret_cast<uintptr_t>(&out16);
            r.rdx = gc.addr();
            r.r8 = b2001.addr();
            r.r9 = reinterpret_cast<uintptr_t>(&opt_none);
            if (apply) adapter.on_apply_find_call(&r);
            else adapter.on_can_use_find_call(&r);
            KilnBuffRoomRefusal row{};
            uint32_t count = 0;
            check(mgr.service_take_refusals(&row, 1, &count) == KILN_OK && count == 1 && row.item == expected,
                  "both preflights and consuming Apply report the actual item");
        }
        set_stack_u64(0x58, 0);
        set_stack_u64(0x70, 0);
        set_stack_u64(0x68, 0);
    }
    // Active: Hook 1 (ApplyFindCall) handles 17th buff -> writes Result16, sets RAX=out, RIP=site+5, preserves all other regs!
    mgr.set_active(true);
    bs::BuffRow* banked_slot = nullptr;
    {
        KilnRegisters r = make_sentinels(sites.apply_find_call);
        r.rcx = reinterpret_cast<uintptr_t>(&out16);
        r.rdx = gc.addr();
        r.r8 = b2001.addr();
        r.r9 = reinterpret_cast<uintptr_t>(&opt_none);
        const KilnRegisters before = r;
        adapter.on_apply_find_call(&r);
        check(r.rip == sites.apply_find_call + 5u && r.rax == r.rcx, "ApplyFindCall skips CALL and sets RAX=out");
        check(out16.status == bs::kFindSlotOk && out16.zero == 0 && out16.slot != nullptr, "ApplyFindCall writes valid bank Result16");
        check(r.rflags == before.rflags && r.rbx == before.rbx && r.rsi == before.rsi && r.rdi == before.rdi &&
                  r.r12 == before.r12 && r.r13 == before.r13 && r.r14 == before.r14 && r.r15 == before.r15 &&
                  std::memcmp(&r.xmm0, &before.xmm0, sizeof r.xmm0) == 0,
              "ApplyFindCall preserves all non-output registers and flags");
        banked_slot = out16.slot;
        banked_slot->entity = 9001;
        banked_slot->type = 2001;
        banked_slot->state = 0;
    }

    // Active: Hook 2 (CanUseFindCall) on banked buff 2001 returns banked row; on new buff 2002 returns immutable empty row!
    const FakeBuffType& b2002 = *std::find_if(defs.begin(), defs.end(), [](const FakeBuffType& t) { return t.id() == 2002; });
    {
        out16 = {};
        KilnRegisters r = make_sentinels(sites.canuse_find_call);
        r.rcx = reinterpret_cast<uintptr_t>(&out16);
        r.rdx = gc.addr();
        r.r8 = b2002.addr();
        r.r9 = reinterpret_cast<uintptr_t>(&opt_none);
        adapter.on_can_use_find_call(&r);
        check(r.rip == sites.canuse_find_call + 5u && r.rax == r.rcx && out16.status == bs::kFindSlotOk &&
                  out16.slot == &bs::kImmutableEmptyRow,
              "CanUseFindCall hands immutable empty row on read-only new buff");
    }

    // Hook 5 (AppliedBuffEvent): seeds [rax+0x10] = 1 when edx==1; leaves untouched when edx==0 (Food)!
    {
        uint32_t ev_buf[8]{};
        KilnRegisters r = make_sentinels(sites.applied_event);
        r.rax = reinterpret_cast<uintptr_t>(ev_buf);
        r.rsi = gc.addr();
        r.rdx = 0;  // Food
        adapter.on_applied_event(&r);
        check(ev_buf[4] == 0, "AppliedBuffEvent ignores Food branch (edx==0)");
        r.rdx = 1;  // Buff
        const KilnRegisters before = r;
        adapter.on_applied_event(&r);
        check(ev_buf[4] == 1 && std::memcmp(&r, &before, sizeof r) == 0,
              "AppliedBuffEvent seeds count=1 on Buff branch with zero register clobber");
    }

    // Hook 6 (hasBuff), Hook 7 (Lock), Hook 8 (interaction_attempt): bank hit jumps to hit target; miss falls through!
    {
        uintptr_t vm_ctx = fake_prog_ctx;
        alignas(16) uint8_t vm_obj[0x40]{};
        const uintptr_t vm_ctx_ptr = reinterpret_cast<uintptr_t>(&vm_ctx);
        std::memcpy(vm_obj + 0x30, &vm_ctx_ptr, sizeof vm_ctx_ptr);
        uint32_t target_arg = 1;

        KilnRegisters r = make_sentinels(sites.has_mid);
        r.rax = gc.addr();
        r.rbx = 2001;
        r.rsi = reinterpret_cast<uintptr_t>(&target_arg);
        r.r14 = reinterpret_cast<uintptr_t>(vm_obj);
        adapter.on_has_mid(&r);
        check(r.rip == sites.has_hit, "BuffHasMid jumps to BuffHasHit on banked type 2001");

        r.rip = sites.has_mid;
        r.rbx = 9999;
        adapter.on_has_mid(&r);
        check(r.rip == sites.has_mid, "BuffHasMid falls through on missing type");

        KilnRegisters rl = make_sentinels(sites.lock_mid);
        rl.rdx = gc.addr();
        rl.r8 = 2001;
        adapter.on_lock_mid(&rl);
        check(rl.rip == sites.lock_hit, "BuffLockMid jumps to BuffLockHit on banked type 2001");

        KilnRegisters ra = make_sentinels(sites.attempt_mid);
        ra.rax = gc.addr();
        ra.rdx = 2001;
        adapter.on_attempt_mid(&ra);
        check(ra.rip == sites.attempt_hit, "BuffAttemptMid jumps to BuffAttemptHit on banked type 2001");
    }

    // Hook 3 (RemoveMid): marks banked 2001 cleansed and ORs 1 into r8b; ignores physical hit 1001!
    {
        KilnRegisters rr = make_sentinels(sites.remove_mid);
        rr.r10 = gc.addr();
        rr.rdx = 2001;
        rr.r8 = 0x0808080808080800ull;  // r8b == 0
        const KilnRegisters before = rr;
        adapter.on_remove_mid(&rr);
        check((rr.r8 & 0xFFu) == 1u && (rr.r8 >> 8) == (before.r8 >> 8) && rr.rip == sites.remove_mid &&
                  banked_slot->cleansed(),
              "BuffRemoveMid marks banked row cleansed and sets r8b=1 preserving upper bytes");
    }

    // Hook 4 (UpdateExit): first exit redirects to BuffUpdateBody with RSI=bank, R14=hwm; second exit falls through & sets r15b if dirty!
    {
        KilnRegisters ru = make_sentinels(sites.update_exit);
        ru.rsi = reinterpret_cast<uintptr_t>(gc.c.buffs + 16);
        ru.r14 = 0;
        ru.r15 = 0x1515151515151500ull;
        adapter.on_update_exit(&ru);
        check(ru.rip == sites.update_body && ru.rsi == reinterpret_cast<uintptr_t>(banked_slot) && ru.r14 == 1,
              "BuffUpdateExit first exit redirects to BuffUpdateBody over bank");

        // Simulate game loop clearing cleansed banked_slot, advancing RSI to end of bank!
        banked_slot->clear();
        ru.rip = sites.update_exit;
        ru.rsi = reinterpret_cast<uintptr_t>(banked_slot + 1);
        ru.r14 = 0;
        // Replace slot 15 with hidden 2002 so placement spills it and sets dirty_window!
        gc.c.buffs[15] = {9002, 2002, 0};
        adapter.on_update_exit(&ru);
        check(ru.rip == sites.update_exit && (ru.r15 & 0xFFu) == 1u,
              "BuffUpdateExit second exit runs placement and ORs dirty into r15b");
        check(gc.c.buffs[15].truly_empty() && mgr.service_contains(1, 2002) == 1,
              "BuffUpdateExit placement spilled 2002 cleanly via MidAdapter");
    }
    check(gc.invariants_ok(), "canaries intact after all 8 MidAdapter checks");
}

// ---- Test 10: Full 5-group Character Capture proof (17, 40, 128 saved; <=16 buffs & <=38 records; exact selection;
//               byte-exact untouched live container & bank; mid-capture failure changes nothing; MidAdapter::on_capture_mid)
void test_capture_save_proof_and_mid_adapter() {
    // Build a full registry with 132 saved generic Buffs (10001..10132), 20 unsaved generic Buffs (20001..20020),
    // PLUS all 22 saveable other-group records (4 Food, 16 Debuff, 1 Rested, 1 TerrainDebuff) so total possible
    // non-generic saved records == 22 and 22 + 16 == 38 (the exact character save slice ceiling 0x26!).
    std::vector<FakeBuffType> defs;
    std::unordered_set<uint32_t> ik, pk;
    auto add = [&](uint32_t id, uint8_t slot, bool saved, bool hide = false) {
        FakeBuffType t;
        t.set(id, slot, 3, saved, hide);
        defs.push_back(t);
    };
    for (uint32_t i = 0; i < 132; ++i) add(10001 + i, 1, true, false);
    for (uint32_t i = 0; i < 20; ++i) add(20001 + i, 1, false, true);
    // Exact IDs matching GuardedContainer::populate_other_groups(), all marked isSaved=1!
    add(0x89CB0B34u, 0, true);
    add(0xF00D0001u, 0, true);
    add(0xF00D0002u, 0, true);
    add(0xF00D0003u, 0, true);
    for (uint32_t i = 0; i < 16; ++i) add(0xDEB00000u + i, 2, true);
    add(0xAE570001u, 3, true);
    add(0x7E440001u, 4, true);

    SimHarness h;
    h.init_defs(defs, ik, pk);
    h.mgr.set_step(500);

    bs::HookSites sites{};
    sites.apply_find_call = 0x1401611efull;
    sites.canuse_find_call = 0x1401638e5ull;
    sites.consume_ret = 0x140077141ull;
    sites.canuse_ret_a = 0x1400b4d1cull;
    sites.canuse_ret_b = 0x1400b5cf1ull;
    sites.remove_mid = 0x14005e4e0ull;
    sites.update_exit = 0x14005f3f4ull;
    sites.update_body = 0x14005f380ull;
    sites.applied_event = 0x14016bc92ull;
    sites.has_mid = 0x14018b7b0ull;
    sites.has_hit = 0x14018b84full;
    sites.lock_mid = 0x1400a5642ull;
    sites.lock_hit = 0x1400a56b1ull;
    sites.attempt_mid = 0x1400a6b1cull;
    sites.attempt_hit = 0x1400a6d5dull;
    sites.capture_mid = 0x14073242eull;
    sites.apply_ctx_off = 0x40;
    sites.canuse_ret_off = 0x58;
    sites.canuse_ctx_off = 0x88;
    sites.update_cont_off = 0x30;
    sites.update_ctx_off = 0x40;
    sites.event_count_off = 0x10;
    sites.has_vm_ctx_off = 0x30;
    sites.capture_cont_off = 0xa0;
    sites.capture_status_off = 0xb0;
    sites.capture_reg_off = 0x90;

    uint32_t fake_tid = 91;
    bs::AdapterEnv env{
        nullptr,
        nullptr,
        [](void* u) -> uint32_t { return *static_cast<uint32_t*>(u); },
        &fake_tid,
    };
    bs::MidAdapter adapter(h.mgr, sites, env);

    struct CharacterRecord {
        uint8_t group;
        uint32_t entity;
        uint32_t type;
    };
    struct FullCaptureResult {
        uint8_t status = 0;  // 0 ok, 0x27 slice overflow / CaptureOne error
        std::vector<CharacterRecord> all_records;
        std::vector<uint32_t> generic_buff_types;
        bool r13_redirected = false;
        bool regs_preserved = false;
    };

    // Exact 5-group characters/Capture simulator driving MidAdapter::on_capture_mid directly over KilnRegisters!
    auto run_full_character_capture = [&](uint32_t player, GuardedContainer& gc, uintptr_t world_override,
                                          int fail_food_at = -1, int fail_buff_at = -1,
                                          uintptr_t reg_override = 0, bool call_after = true) -> FullCaptureResult {
        FullCaptureResult res{};
        constexpr size_t kStockSliceCap = 38;  // 0x26 = 4 Food + 16 Buff + 16 Debuff + 1 Rested + 1 TerrainDebuff

        // Snapshot EVERY live byte of physical BuffContainer AND every live bank row BEFORE capture!
        FakeBuffContainer before_cont = gc.c;
        std::vector<KilnBuffRoomRow> before_bank(112);
        uint32_t before_bank_cnt = 0;
        check(h.mgr.service_rows(player, true, before_bank.data(), 112, &before_bank_cnt) == KILN_OK,
              "snapshot bank rows before capture");
        before_bank.resize(before_bank_cnt);

        const uintptr_t reg = reg_override ? reg_override : h.collection.addr();
        auto capture_one = [&](uint8_t group, const bs::BuffRow& r, bool force_fail) -> uint8_t {
            if (force_fail) return 0x27u;
            if (!r.occupied() || r.cleansed()) return 0u;
            bool err = false;
            if (!bs::capture_type_is_saved(reg, r.type, h.layout, bs::default_memory_ops(), &err) || err) return 0u;
            if (res.all_records.size() >= kStockSliceCap) return 0x27u;  // exact CaptureOne 0x26 overflow check!
            res.all_records.push_back({group, r.entity, r.type});
            if (group == 1) res.generic_buff_types.push_back(r.type);
            return 0u;
        };

        // Group 1: Food [0..3]
        for (int i = 0; i < 4 && res.status == 0; ++i) {
            res.status = capture_one(0, gc.c.food[i], i == fail_food_at);
        }

        // Prepare exact stack frame & registers at BuffCaptureMid (0x73242e / 0xe38dde):
        //   r15 = EntityRef{id, pad, world}, [rbp+0x90] = registry, [rbp+0xa0] = real container, [rbp+0xb0] = food_status
        struct FakeEntityRef {
            uint32_t id;
            uint32_t pad;
            uintptr_t world;
        } eref{player, 0, world_override ? world_override : h.world.addr()};

        alignas(16) uint8_t frame[0x100]{};
        const uintptr_t rbp_addr = reinterpret_cast<uintptr_t>(frame);
        const uintptr_t real_cont = gc.addr();
        std::memcpy(frame + 0x90, &reg, sizeof reg);
        std::memcpy(frame + 0xa0, &real_cont, sizeof real_cont);
        frame[0xb0] = res.status;

        KilnRegisters regs{};
        for (int k = 0; k < 16; ++k) regs.xmm0.bytes[k] = static_cast<uint8_t>(0x30 + k);
        regs.rflags = 0x202u;
        regs.rax = res.status;
        regs.rbx = 0xBBBBBBBBBBBBBBBBull;
        regs.rcx = 0xCCCCCCCCCCCCCCCCull;
        regs.rdx = 0xDDDDDDDDDDDDDDDDull;
        regs.rsi = 0x5151515151515151ull;
        regs.rdi = res.status;
        regs.rbp = rbp_addr;
        regs.rsp = rbp_addr - 0x100;
        regs.r8 = 0x0808080808080808ull;
        regs.r9 = 0x0909090909090909ull;
        regs.r10 = 0x1010101010101010ull;
        regs.r11 = 0x1111111111111111ull;
        regs.r12 = 0x1212121212121212ull;
        regs.r13 = reinterpret_cast<uintptr_t>(gc.c.buffs);
        regs.r14 = 0x1414141414141414ull;
        regs.r15 = reinterpret_cast<uintptr_t>(&eref);
        regs.rip = sites.capture_mid;
        const KilnRegisters regs_before = regs;

        adapter.on_capture_mid(&regs);
        res.r13_redirected = (regs.r13 != regs_before.r13);
        KilnRegisters regs_check = regs;
        regs_check.r13 = regs_before.r13;
        res.regs_preserved = (std::memcmp(&regs_check, &regs_before, sizeof regs_check) == 0);

        // Group 2: Buff [r13 .. r13 + 0xc0) (exact displaced lea r12, [r13+0xc0] loop!)
        const bs::BuffRow* buff_cursor = reinterpret_cast<const bs::BuffRow*>(regs.r13);
        for (int i = 0; i < 16 && res.status == 0; ++i) {
            res.status = capture_one(1, buff_cursor[i], i == fail_buff_at);
        }

        // Groups 3, 4, 5 reload real container from [rbp+0xa0] (untouched by BuffCaptureMid!).
        uintptr_t reloaded_cont = 0;
        std::memcpy(&reloaded_cont, frame + 0xa0, sizeof reloaded_cont);
        check(reloaded_cont == real_cont, "Capture reloads untouched real BuffContainer from [rbp+0xa0]");
        const auto* live = reinterpret_cast<const FakeBuffContainer*>(reloaded_cont);
        for (int i = 0; i < 16 && res.status == 0; ++i) res.status = capture_one(2, live->debuffs[i], false);
        if (res.status == 0) res.status = capture_one(3, live->rested[0], false);
        if (res.status == 0) res.status = capture_one(4, live->terrain[0], false);

        if (call_after) h.mgr.on_capture_after(eref.world, player, regs.r15);

        // Verify live physical BuffContainer AND every bank row are byte-for-byte untouched!
        check(std::memcmp(&before_cont, &gc.c, sizeof before_cont) == 0,
              "live 472-byte BuffContainer is byte-for-byte untouched after capture");
        check(gc.invariants_ok(), "canaries and non-Buff groups untouched after capture");
        std::vector<KilnBuffRoomRow> after_bank(112);
        uint32_t after_bank_cnt = 0;
        check(h.mgr.service_rows(player, true, after_bank.data(), 112, &after_bank_cnt) == KILN_OK &&
                  after_bank_cnt == before_bank_cnt &&
                  (after_bank_cnt == 0 ||
                   std::memcmp(before_bank.data(), after_bank.data(), after_bank_cnt * sizeof(KilnBuffRoomRow)) == 0),
              "all live bank rows are byte-for-byte untouched after capture");
        return res;
    };

    // Exercise the production register adapter even without spill, and with exactly 40 eligible.
    for (const uint32_t saved : {0u, 16u, 40u}) {
        GuardedContainer gc;
        gc.populate_other_groups();
        bs::PlayerRecord pr{9, 0x1000 + saved, 1, gc.addr()};
        h.mgr.sync_players(h.world.addr(), &pr, 1);
        for (uint32_t i = 0; i < saved; ++i) check(h.apply(9, gc, 10001 + i) != 0, "apply saved");
        const auto captured = run_full_character_capture(9, gc, 0);
        const auto expected = std::min(16u, saved);
        check(captured.status == 0 && !captured.r13_redirected && captured.regs_preserved &&
                  captured.generic_buff_types.size() == expected && captured.all_records.size() == 22 + expected,
              "0/16/40 saved with all 22 non-Buff records present");
        for (uint32_t i = 0; i < expected; ++i)
            check(captured.generic_buff_types[i] == 10016 - i, "save preserves physical order");
        KilnBuffRoomRefusal refs[4]{};
        uint32_t n = 0;
        h.mgr.service_take_refusals(refs, 4, &n);
    }

    // ---- Case A: 17 saved buffs (with 22 other-group saved records = 38 max total!) ----
    {
        GuardedContainer gc;
        gc.populate_other_groups();
        bs::PlayerRecord pr{10, 0x1010, 1, gc.addr()};
        h.mgr.sync_players(h.world.addr(), &pr, 1);

        // Put 10 unsaved hidden + 6 saved in window, then 11 more saved into bank BEFORE cleanup (17 saved total).
        for (uint32_t i = 0; i < 10; ++i) check(h.apply(10, gc, 20001 + i) != 0, "10 unsaved in window");
        for (uint32_t i = 0; i < 17; ++i) check(h.apply(10, gc, 10001 + i) != 0, "17 saved across window+bank");

        const FullCaptureResult r17 = run_full_character_capture(10, gc, 0);
        check(r17.status == 0 && r17.r13_redirected && r17.regs_preserved,
              "17 saved capture succeeds via MidAdapter with all non-r13 registers preserved");
        check(r17.generic_buff_types.size() == 16 && r17.all_records.size() == 38,
              "17 saved buffs + 22 other-group saved -> exactly 16 buffs and 38 records in all");
        // Verify exact selection rule: physical eligible saved kept in place, remaining vacancies filled by ascending bank saved!
        // Because FindSlot picks last free physical slot descending (15..0):
        //   20001..20010 occupy slots 15..6; 10001..10006 occupy slots 5..0; 10007..10017 occupy bank[0..10].
        //   In scratch: slots 0..5 keep 10006..10001; slots 6..15 receive bank[0..9] = 10007..10016; 10017 is omitted!
        std::set<uint32_t> got17(r17.generic_buff_types.begin(), r17.generic_buff_types.end());
        check(got17.size() == 16 && !got17.count(10017u), "17 saved chose exact first 16 eligible (10001..10016), omitting 10017");
        for (uint32_t id = 10001; id <= 10016; ++id) check(got17.count(id) == 1, "10001..10016 present in 17-saved capture");

        // Drain REFUSED_SAVED and confirm it reported exact omitted 10017.
        KilnBuffRoomRefusal refs[4]{};
        uint32_t rcnt = 0;
        check(h.mgr.service_take_refusals(refs, 4, &rcnt) == KILN_OK && rcnt == 1 &&
                  refs[0].what == KILN_BUFF_ROOM_REFUSED_SAVED && refs[0].type == 10017u,
              "17 saved emitted REFUSED_SAVED for omitted 10017");
    }

    // ---- Case B: 40 saved buffs (with cleansed + unsaved mixed in + 22 other-group saved) ----
    {
        GuardedContainer gc;
        gc.populate_other_groups();
        bs::PlayerRecord pr{11, 0x1111, 1, gc.addr()};
        h.mgr.sync_players(h.world.addr(), &pr, 1);

        // 4 unsaved + 40 saved, with physical saved 10002 marked cleansed -> 39 eligible saved!
        for (uint32_t i = 0; i < 4; ++i) check(h.apply(11, gc, 20001 + i) != 0, "4 unsaved");
        for (uint32_t i = 0; i < 40; ++i) check(h.apply(11, gc, 10001 + i) != 0, "40 saved");
        check(h.remove(gc, 10002u), "mark 10002 cleansed");

        const FullCaptureResult r40 = run_full_character_capture(11, gc, 0);
        check(r40.status == 0 && r40.r13_redirected && r40.regs_preserved, "40 saved capture succeeds via MidAdapter");
        check(r40.generic_buff_types.size() == 16 && r40.all_records.size() == 38,
              "40 saved buffs + 22 other-group saved -> exactly 16 buffs and 38 records in all");
        std::set<uint32_t> got40(r40.generic_buff_types.begin(), r40.generic_buff_types.end());
        check(got40.size() == 16 && !got40.count(10002u) && got40.count(10017u) == 1 && !got40.count(10018u),
              "40 saved skipped cleansed 10002, promoted bank 10017 to reach 16, omitted 10018+");
    }

    // ---- Case C: 128 saved buffs (full 16 window + 112 bank, plus mixed 8 unsaved + 8 saved window + 112 saved bank) ----
    {
        GuardedContainer gc;
        gc.populate_other_groups();
        bs::PlayerRecord pr{12, 0x1212, 1, gc.addr()};
        h.mgr.sync_players(h.world.addr(), &pr, 1);

        for (uint32_t i = 0; i < 128; ++i) check(h.apply(12, gc, 10001 + i) != 0, "fill all 128 slots with saved buffs");
        KilnBuffRoomBudget b128 = make_budget();
        check(h.mgr.service_budget(12, gc.addr(), true, true, &b128) == KILN_OK && b128.used == 128 && b128.saved == 128 &&
                  b128.saved_over == 112,
              "budget reports 128/128 used, 128 saved, 112 saved_over");

        // All 16 physical slots already hold eligible saved buffs -> no redirect needed, exact 16 physical captured, 38 total!
        const FullCaptureResult r128a = run_full_character_capture(12, gc, 0);
        check(r128a.status == 0 && !r128a.r13_redirected && r128a.regs_preserved,
              "128 all-saved with 16 physical saved keeps stock r13");
        check(r128a.generic_buff_types.size() == 16 && r128a.all_records.size() == 38,
              "128 saved buffs + 22 other-group saved -> at most 16 buffs and 38 records in all");

        // Now make 8 physical slots unsaved (keeping 8 physical saved + 112 banked saved = 120 saved across 128 total):
        // Capture MUST redirect, keep the 8 physical saved in place, and fill the 8 unsaved positions with bank[0..7]!
        for (uint32_t i = 0; i < 8; ++i) gc.c.buffs[i] = {70000 + i, 20001 + i, 0};
        const FullCaptureResult r128b = run_full_character_capture(12, gc, 0);
        check(r128b.status == 0 && r128b.r13_redirected && r128b.regs_preserved,
              "128 total (8 unsaved + 8 saved physical + 112 saved bank) redirects cleanly");
        check(r128b.generic_buff_types.size() == 16 && r128b.all_records.size() == 38,
              "128 mixed capture holds exactly 16 buffs and 38 records in all");
        std::set<uint32_t> got128b(r128b.generic_buff_types.begin(), r128b.generic_buff_types.end());
        check(got128b.size() == 16, "16 distinct saved buffs selected from 120 eligible");
        for (uint32_t i = 8; i < 16; ++i)
            check(got128b.count(gc.c.buffs[i].type) == 1, "all 8 physical saved buffs retained");
        for (uint32_t j = 0; j < 8; ++j)
            check(got128b.count(10017 + j) == 1, "first 8 ascending bank saved buffs selected");
    }

    // ---- Case D: Capture failing halfway through changes nothing & never wedges subsequent captures ----
    {
        GuardedContainer gc;
        gc.populate_other_groups();
        bs::PlayerRecord pr{13, 0x1313, 1, gc.addr()};
        h.mgr.sync_players(h.world.addr(), &pr, 1);

        for (uint32_t i = 0; i < 10; ++i) check(h.apply(13, gc, 20001 + i) != 0, "10 unsaved");
        for (uint32_t i = 0; i < 20; ++i) check(h.apply(13, gc, 10001 + i) != 0, "20 saved");

        // D1: Food fails at row #2 -> on_capture_mid sees food_status != 0, does not redirect, live bytes untouched.
        const FullCaptureResult rf1 = run_full_character_capture(13, gc, 0, /*fail_food_at=*/2);
        check(rf1.status == 0x27u && !rf1.r13_redirected && rf1.regs_preserved && rf1.generic_buff_types.empty(),
              "mid-Food capture failure does not redirect and preserves all live rows");

        // D2: Buff fails halfway through at Buff row #6 -> abort mid-loop, on_capture_after clears scratch lock,
        // live container & bank untouched, and the VERY NEXT capture succeeds with all 16 buffs & 38 records!
        const FullCaptureResult rf2 = run_full_character_capture(13, gc, 0, -1, /*fail_buff_at=*/6);
        check(rf2.status == 0x27u && rf2.r13_redirected && rf2.regs_preserved && rf2.generic_buff_types.size() <= 6,
              "mid-Buff capture failure propagates error cleanly and leaves live rows untouched");

        const auto stock = run_full_character_capture(13, gc, 0x99990000ull, -1, 6);
        check(stock.status == rf2.status && stock.generic_buff_types == rf2.generic_buff_types &&
                  stock.all_records.size() == rf2.all_records.size(), "halfway failure returns stock status and prefix");
        const FullCaptureResult rok = run_full_character_capture(13, gc, 0);
        check(rok.status == 0 && rok.r13_redirected && rok.generic_buff_types.size() == 16 &&
                  rok.all_records.size() == 38,
              "capture immediately after a halfway failure succeeds with exact 16 buffs and 38 records");

        // D3: Wrong world (hosted client world) -> on_capture_mid does NOT redirect and touches nothing!
        const FullCaptureResult rw = run_full_character_capture(13, gc, /*world_override=*/0x99990000ull);
        check(!rw.r13_redirected && rw.regs_preserved, "wrong world in EntityRef leaves Capture untouched");
    }
}

// ====================================================================================================================
// 11. The keys of the templates and items, read over many steps
// ====================================================================================================================
void test_key_scan() {
    std::vector<uint32_t> world(1000);
    for (uint32_t i = 0; i < world.size(); ++i) world[i] = i + 1;
    bs::KeyScan scan;
    size_t visits = 0;
    const auto step = [&](size_t budget) {
        visits = 0;
        return scan.step(budget, [&] { return world.size(); }, [&](size_t i, bs::PolicyKeys& k) { ++visits, k.interaction.insert(world[i]); });
    };
    check(scan.idle() && !step(256) && visits == 0, "nothing asked for: nothing read");
    scan.want();
    size_t steps = 0, most = 0, all = 0;
    for (bool done = false; !done; ++steps) done = step(256), most = std::max(most, visits), all += visits;
    check(steps == 4 && most == 256 && all == 1000, "a pass reads each entry once and at most its budget in a step");
    check(scan.idle() && scan.take().interaction.size() == 1000, "and has every key at its end");
    check(!step(256) && visits == 0, "then it rests");

    // a change behind the place the pass has reached: another pass follows it
    scan.want();
    check(!step(256), "a pass under way");
    world[3] = 5000;
    scan.want();
    size_t passes = 0;
    bs::PolicyKeys last;
    for (steps = 0; !scan.idle() && steps < 100; ++steps)
        if (step(256)) ++passes, last = scan.take();
    check(passes == 2 && last.interaction.count(5000) == 1 && last.interaction.count(4) == 0, "a change during a pass is read by the next one");

    // a mod that changes something in every step cannot keep a pass from ending
    passes = 0;
    for (steps = 0; steps < 40; ++steps) {
        scan.want();
        if (step(256)) ++passes;
        check(visits <= 256, "never more than the budget");
    }
    check(passes == 10, "passes end while something changes in every step");

    // the world's start reads everything at once
    scan.reset(), scan.want();
    check(step(SIZE_MAX) && visits == 1000 && scan.idle(), "without a limit one step is the whole pass");
}

}  // namespace

int main() {
    test_key_scan();
    test_layout_and_stock_parity();
    test_window_policy_and_spill_at_16();
    test_capacity_128_refusal_and_lifecycle();
    test_reentry_forced_provisional_and_policies();
    test_capture_selection();
    test_lifecycle_safety_and_contracts();
    test_sync_players_alone_retires();
    test_failed_write_rollback();
    test_concurrent_disjoint_owners();
    test_mid_adapter_first_eight();
    test_capture_save_proof_and_mid_adapter();
    std::printf("gamedata-buff-slots-test: %d passed, %d failed\n", g_passed.load(), g_failed.load());
    return g_failed.load() ? 1 : 0;
}
