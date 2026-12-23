// SPDX-License-Identifier: MIT
// gate: binder creatureState (animation state holds: per-owner animation graph state overrides, written in kiln.world's After stage on locomotion_animation)
// kiln.creatures: per-owner animation state holds (used by VillagerCombat for downed poses).
//
// In the server world, locomotion_animation is the last program that writes ServerAnimationGraphInput before
// server_to_network_animation_graph_input (which memcmp-copies 568 bytes to NetworkAnimationGraphInput and marks it
// written when any byte differs) and server_update_animation_graph_2. An After stage on locomotion_animation overrides
// ServerAnimationGraphInput.animationStateId for held entities (and bumps retriggerCount once per requested retrigger,
// plus clears animationRootMotionMask if set). Because the write lands before server_to_network_animation_graph_input,
// changes replicate cleanly to clients with zero redundant network traffic while the state stays constant, and dropping
// the hold immediately returns animation control to locomotion_animation on the next step.
//
// The same stage writes the graph numbers mods hold (graph_input_*, since 0.2.0-dev.33.28) into animationInputs.floatInputs, a fixed
// array of {id hash, float}. server_clear_animation_graph_inputs empties it every step before anything fills it, from the
// front and without looking for the id (the game's writers append; its readers take the first match and stop at the first
// empty place). So a held number overwrites the game's place of the same id, else takes the first empty one, never another
// id's; a released number needs nothing written back.
// The programs run in the order the game registers them: whatever fills the places before locomotion_animation (sequences'
// numbers in actor_locomotion among it) is there when the stage looks, so a creature's own numbers always come first. One
// program appends a number later: player_daytime_animation_input_2, on players (server_fishing_rod_animation does on rods,
// which have no Locomotion). So a player's last place stays the game's (docs/re/npc-internals.md 2.5).
//
// Threads: the *_api functions (but anim_state_status_api), anim_state_pre, anim_state_release_owner and
// anim_state_world_event run on the tick thread (no slice runs: the published snapshot can be swapped, and a held number's
// cell stored). The After stage runs on the slice's thread, reading the snapshot through one atomic load and each number
// through one. A replaced snapshot is freed in the next Pre, where no slice runs: a mod's program may hold or release on
// the tick thread while the step's other slices still read it.
#include <algorithm>
#include <bit>
#include <cmath>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <unordered_set>

#include "internal.h"
#include "../owner_retire.h"
#include "services/kiln_caps.h"
#include "services/kiln_world.h"

namespace kcr {

namespace {

constexpr char kBodyRow[] = "villagers.combat.body";
constexpr char kProgram[] = "locomotion_animation";
constexpr char kComponent[] = "ServerAnimationGraphInput";
constexpr int32_t kPriority = 1000000;  // Afters run in reverse priority order: runs last, right before replication
constexpr char kInputsType[] = "keen::AnimationGraphFloatInput";
constexpr uint32_t kLocomotion = ecs_hash("Locomotion");  // the template component locomotion_animation runs for
constexpr uint32_t kGraphTemplate = ecs_hash("AnimationGraphResourceComponent2");
constexpr char kNoView[] = "no slot view";
constexpr char kRow[] = "creatures.animation";  // held states and held numbers: whether the stage can write them here

const KilnWorldApi* W = nullptr;
const KilnCapsApi* g_caps = nullptr;

struct Layer {
    KilnOwner owner = 0;
    uint32_t state_id = 0;
    std::shared_ptr<std::atomic<uint8_t>> retrigger_pending;  // non-null & 1: bump retriggerCount once, then 0
};

// An entity id is used again after its creature is gone: what tells the two apart.
struct Who {
    uint32_t generation = 0;  // kiln.world's, 0 when it has none for the id or could not read it just now
    uintptr_t template_info = 0;
};

struct Hold {
    Who who;
    std::vector<Layer> stack;  // stack.back() wins
};

// One held number's value and what became of it, shared by the tick (which stores the value) and the stage.
struct Cell {
    std::atomic<uint32_t> bits{0};
    std::atomic<uint8_t> state{KILN_GRAPH_INPUT_WAITING};
    std::atomic<bool> added{false};  // the last write took an empty place, not one the game had filled
};

struct NumberLayer {
    uint64_t id = 0;
    KilnOwner owner = 0;
    uint32_t input = 0;
    int32_t priority = 0;
    std::shared_ptr<Cell> cell;
};

struct Numbers {
    Who who;
    bool player = false;              // the game adds a number of its own after the stage
    std::vector<NumberLayer> layers;  // in the order they were held
};

struct Write {
    uint32_t input = 0;
    std::shared_ptr<Cell> cell;
};

struct Entry {
    KilnEntity entity = 0;
    bool has_state = false;
    uint32_t state_id = 0;
    std::shared_ptr<std::atomic<uint8_t>> retrigger_pending;
    uint32_t keep = 0;           // places at the end that stay the game's
    std::vector<Write> numbers;  // the winning hold of each input
    std::shared_ptr<std::atomic<uint8_t>> restart;  // non-null & 1: bump retriggerCount once, whatever is shown, then 0
};

struct Snapshot {
    std::vector<Entry> entries;  // sorted by entity
};

std::atomic<const Snapshot*> g_live{nullptr};
std::vector<std::unique_ptr<const Snapshot>> g_retired;  // tick: replaced since the last Pre

std::unordered_map<KilnEntity, Hold> g_holds;       // tick
std::unordered_map<KilnEntity, Numbers> g_numbers;  // tick
struct Restart {
    Who who;
    std::shared_ptr<std::atomic<uint8_t>> pending;
};
std::unordered_map<KilnEntity, Restart> g_restarts;  // tick: until the stage has taken them
std::unordered_map<uint64_t, KilnEntity> g_number_of;  // tick: hold id -> its creature
uint64_t g_next_number = 1;                           // tick: never reused, also across worlds
struct Left {
    KilnEntity entity;
    uint32_t input;
};
std::vector<Left> g_left;        // tick: numbers we added that were released since the places were last written
uint64_t g_left_at = 0;          // s_slices then
constexpr uint32_t kNoReport = UINT32_MAX;
uint32_t g_row_state = kNoReport, g_row_reason = 0;  // tick: what kRow last said

bool g_layout_tried = false;
int64_t g_off_state = -1;        // ServerAnimationGraphInput.animationStateId (4 bytes)
int64_t g_off_retrigger = -1;    // ServerAnimationGraphInput.retriggerCount (4 bytes)
int64_t g_off_root_motion = -1;  // ServerAnimationGraphInput.animationRootMotionMask (1 byte, optional)
std::string g_layout_err;

bool g_numbers_tried = false;
int64_t g_off_numbers = -1;  // ServerAnimationGraphInput.animationInputs.floatInputs
uint32_t g_places = 0, g_place_size = 0, g_off_hash = 0, g_off_value = 0;
std::string g_numbers_err;

uint32_t g_state = KILN_VILLAGER_BRAINS_OFF;
int g_armed = -1;  // this world: -1 undecided, 0 idle, 1 armed
KilnHandle g_wrap = 0;
int32_t g_list = -1, g_slot = -1;  // ServerAnimationGraphInput in locomotion_animation's descriptor
std::string g_detail = "no animation state or graph number holds active";
std::mutex g_detail_mu;

std::atomic<uint64_t> s_slices{0}, s_writes{0}, s_retriggers{0}, s_slot_misses{0};
std::atomic<uint32_t> s_held{0}, s_state{KILN_VILLAGER_BRAINS_OFF};

void set_detail(std::string text) {
    std::lock_guard lock(g_detail_mu);
    g_detail = std::move(text);
}

const char* state_name(uint32_t st) {
    switch (st) {
        case KILN_VILLAGER_BRAINS_OFF: return "off";
        case KILN_VILLAGER_BRAINS_WAITING: return "waiting";
        case KILN_VILLAGER_BRAINS_PENDING: return "pending";
        case KILN_VILLAGER_BRAINS_ACTIVE: return "active";
        case KILN_VILLAGER_BRAINS_FAILED: return "failed";
        default: return "unknown";
    }
}

void set_state(uint32_t st, std::string text) {
    if (st != g_state || text != g_detail) {
        if (st == KILN_VILLAGER_BRAINS_FAILED) KC_W("anim_state: %s: %s", state_name(st), text.c_str());
        else KC_I("anim_state: %s: %s", state_name(st), text.c_str());
    }
    g_state = st;
    s_state.store(st, std::memory_order_relaxed);
    set_detail(std::move(text));
}

bool resolve_layout() {
    if (g_layout_tried) return g_off_state >= 0;
    g_layout_tried = true;
    TypeInfo t;
    std::string err;
    if (!type_info("keen::ecs::ServerAnimationGraphInput", &t, &err)) {
        g_layout_err = "ServerAnimationGraphInput reflection unavailable: " + err;
        return false;
    }
    uint32_t off = 0, sz = 0;
    if (!field_layout(t, "animationStateId", &off, &sz) || sz != 4) {
        g_layout_err = "ServerAnimationGraphInput.animationStateId field layout unavailable";
        return false;
    }
    g_off_state = static_cast<int64_t>(off);
    if (field_layout(t, "retriggerCount", &off, &sz) && sz == 4) g_off_retrigger = static_cast<int64_t>(off);
    if (field_layout(t, "animationRootMotionMask", &off, &sz) && sz == 1) g_off_root_motion = static_cast<int64_t>(off);
    return true;
}

bool resolve_numbers() {
    if (!resolve_layout()) {
        g_numbers_err = g_layout_err;
        return false;
    }
    if (g_numbers_tried) return g_off_numbers >= 0;
    g_numbers_tried = true;
    TypeInfo t, element;
    std::string err;
    if (!type_info("keen::ecs::ServerAnimationGraphInput", &t, &err) || !type_info(kInputsType, &element, &err)) {
        g_numbers_err = "the float inputs' reflection is unavailable: " + err;
        return false;
    }
    uint32_t off = 0, size = 0, hash = 0, hash_size = 0, value = 0, value_size = 0;
    if (!field_layout(t, "animationInputs.floatInputs", &off, &size) || !field_layout(element, "hash", &hash, &hash_size) ||
        !field_layout(element, "value", &value, &value_size) || hash_size != 4 || value_size != 4 || element.size < 8 ||
        !size || size % element.size || off + static_cast<uint64_t>(size) > t.size) {
        g_numbers_err = "the float inputs' field layout differs on this build";
        return false;
    }
    g_places = size / element.size;
    g_place_size = element.size;
    g_off_hash = hash;
    g_off_value = value;
    g_off_numbers = off;
    return true;
}

Who who_is(KilnEntity e) {
    Who w;
    seh_record_template(world(), e, &w.template_info);
    if (W && W->header.size >= offsetof(KilnWorldApi, entity_open) + sizeof(W->entity_open) && W->entity_open) {
        KilnObjectRef ref{};
        ref.size = sizeof ref;
        if (W->entity_open(g_owner, 0, KILN_WORLD_SERVER, 0, e, &ref) == KILN_OK) w.generation = ref.generation;
    }
    return w;
}

// Whether the id still names the creature a hold was made for. Its generation says so; without one on either side (no
// ledger on this build, a read refused this once) its template does.
bool still(Who& then, KilnEntity e) {
    if (!entity_exists(e)) return false;
    const Who now = who_is(e);
    if (then.generation && now.generation) return then.generation == now.generation;
    if (then.template_info != now.template_info) return false;
    if (!then.generation) then.generation = now.generation;
    return true;
}

// Which layer each input of a creature gets: the highest priority, among equals the one held first.
const NumberLayer* winner_of(const Numbers& n, uint32_t input) {
    const NumberLayer* best = nullptr;
    for (const NumberLayer& l : n.layers)
        if (l.input == input && (!best || l.priority > best->priority)) best = &l;
    return best;
}

const Entry* find_entry(const std::vector<Entry>& v, KilnEntity e) {
    auto it = std::lower_bound(v.begin(), v.end(), e, [](const Entry& a, KilnEntity b) { return a.entity < b; });
    return it != v.end() && it->entity == e ? &*it : nullptr;
}

void publish() {
    auto next = std::make_unique<Snapshot>();
    next->entries.reserve(g_holds.size() + g_numbers.size());
    uint32_t held_states = 0;
    for (const auto& [e, h] : g_holds) {
        if (h.stack.empty()) continue;
        const Layer& top = h.stack.back();
        next->entries.push_back(Entry{e, true, top.state_id, top.retrigger_pending, 0, {}, nullptr});
        ++held_states;
    }
    std::sort(next->entries.begin(), next->entries.end(), [](const Entry& a, const Entry& b) { return a.entity < b.entity; });
    for (const auto& [e, n] : g_numbers) {
        std::vector<Write> writes;
        for (const NumberLayer& l : n.layers) {
            if (winner_of(n, l.input) != &l) {
                l.cell->state.store(KILN_GRAPH_INPUT_OUTRANKED, std::memory_order_relaxed);
                continue;
            }
            if (l.cell->state.load(std::memory_order_relaxed) == KILN_GRAPH_INPUT_OUTRANKED)
                l.cell->state.store(KILN_GRAPH_INPUT_WAITING, std::memory_order_relaxed);  // its turn, from the next step on
            writes.push_back(Write{l.input, l.cell});
        }
        if (writes.empty()) continue;
        auto it = std::lower_bound(next->entries.begin(), next->entries.end(), e,
                                   [](const Entry& a, KilnEntity b) { return a.entity < b; });
        if (it == next->entries.end() || it->entity != e) it = next->entries.insert(it, Entry{e, false, 0, nullptr, 0, {}, nullptr});
        it->keep = n.player ? 1 : 0;
        it->numbers = std::move(writes);
    }
    for (const auto& [e, r] : g_restarts) {
        auto it = std::lower_bound(next->entries.begin(), next->entries.end(), e,
                                   [](const Entry& a, KilnEntity b) { return a.entity < b; });
        if (it == next->entries.end() || it->entity != e) it = next->entries.insert(it, Entry{e, false, 0, nullptr, 0, {}, nullptr});
        it->restart = r.pending;
    }
    s_held.store(held_states, std::memory_order_relaxed);
    g_retired.emplace_back(g_live.exchange(next.release(), std::memory_order_acq_rel));
}

// ---- the stage (slice thread) ----

struct SliceCtx {
    KilnGameSlice* slice;
    const Snapshot* snap;
    int64_t off_state;
    int64_t off_retrigger;
    int64_t off_root_motion;
    int64_t off_numbers;
    uint32_t places, place_size, off_hash, off_value;
};

// The held numbers into the creature's places, the last `keep` empty ones left alone: true when a byte changed.
bool write_numbers(const SliceCtx& c, uint8_t* d, const std::vector<Write>& numbers, uint32_t keep) {
    bool changed = false;
    for (const Write& w : numbers) {
        const uint32_t bits = w.cell->bits.load(std::memory_order_relaxed);
        uint8_t* empty = nullptr;
        bool found = false;
        for (uint32_t i = 0; i < c.places; ++i) {
            uint8_t* place = d + c.off_numbers + static_cast<size_t>(i) * c.place_size;
            uint32_t hash = 0;
            std::memcpy(&hash, place + c.off_hash, 4);
            if (!hash) {
                if (i + keep < c.places) empty = place;
                break;
            }
            if (hash != w.input) continue;
            found = true;
            if (std::memcmp(place + c.off_value, &bits, 4)) {
                std::memcpy(place + c.off_value, &bits, 4);
                changed = true;
            }
        }
        const bool add = !found && empty;
        if (add) {
            std::memcpy(empty + c.off_value, &bits, 4);
            std::memcpy(empty + c.off_hash, &w.input, 4);
            found = changed = true;
        }
        w.cell->added.store(add, std::memory_order_relaxed);
        w.cell->state.store(found ? KILN_GRAPH_INPUT_APPLIED : KILN_GRAPH_INPUT_NO_PLACE, std::memory_order_relaxed);
    }
    return changed;
}

uint32_t KILN_CALL each(uint64_t* iter, uint32_t, KilnEntity e, void* user) {
    auto& c = *static_cast<SliceCtx*>(user);
    const Entry* ent = find_entry(c.snap->entries, e);
    if (!ent) return 0;
    uint32_t n = 0;
    uint8_t writable = 0;
    auto* d = static_cast<uint8_t*>(W->game_slice_slot(c.slice, iter, g_list, g_slot, &n, &writable));
    if (!d || !writable) {
        s_slot_misses.fetch_add(1, std::memory_order_relaxed);
        return 1;
    }
    if (n && (static_cast<uint64_t>(c.off_state) + 4 > n ||
              (c.off_retrigger >= 0 && static_cast<uint64_t>(c.off_retrigger) + 4 > n) ||
              (c.off_root_motion >= 0 && static_cast<uint64_t>(c.off_root_motion) + 1 > n) ||
              (!ent->numbers.empty() && static_cast<uint64_t>(c.off_numbers) + uint64_t{c.places} * c.place_size > n))) {
        s_slot_misses.fetch_add(1, std::memory_order_relaxed);
        return 1;
    }
    // server_to_network_animation_graph_input sees the change by comparing bytes (see the state writes below)
    if (!ent->numbers.empty() && write_numbers(c, d, ent->numbers, ent->keep)) W->game_slice_mark(c.slice, iter, g_list, g_slot);
    if (ent->restart && c.off_retrigger >= 0 && ent->restart->load(std::memory_order_relaxed) != 0 &&
        ent->restart->exchange(0, std::memory_order_relaxed) != 0) {
        W->game_slice_mark(c.slice, iter, g_list, g_slot);
        uint32_t count = 0;
        std::memcpy(&count, d + c.off_retrigger, 4);
        ++count;
        std::memcpy(d + c.off_retrigger, &count, 4);
        s_retriggers.fetch_add(1, std::memory_order_relaxed);
    }
    if (!ent->has_state) return 0;
    uint32_t cur_state = 0;
    std::memcpy(&cur_state, d + c.off_state, 4);
    const bool need_retrigger = ent->retrigger_pending &&
                                ent->retrigger_pending->load(std::memory_order_relaxed) != 0 &&
                                ent->retrigger_pending->exchange(0, std::memory_order_relaxed) != 0;
    const bool clear_rm = c.off_root_motion >= 0 && d[c.off_root_motion] != 0;
    if (cur_state == ent->state_id && !need_retrigger && !clear_rm) return 0;
    // ServerAnimationGraphInput has no replication change tracker of its own (server_to_network_animation_graph_input
    // compares bytes and marks NetworkAnimationGraphInput), so KILN_ERR_UNAVAILABLE from game_slice_mark is expected.
    W->game_slice_mark(c.slice, iter, g_list, g_slot);
    if (cur_state != ent->state_id) {
        std::memcpy(d + c.off_state, &ent->state_id, 4);
        s_writes.fetch_add(1, std::memory_order_relaxed);
    }
    if (need_retrigger && c.off_retrigger >= 0) {
        uint32_t rc = 0;
        std::memcpy(&rc, d + c.off_retrigger, 4);
        ++rc;
        std::memcpy(d + c.off_retrigger, &rc, 4);
        s_retriggers.fetch_add(1, std::memory_order_relaxed);
    }
    if (clear_rm) d[c.off_root_motion] = 0;
    return 0;
}

void KILN_CALL stage(KilnGameSlice* slice, void*) {
    if (!slice || slice->world_kind != KILN_WORLD_SERVER || !slice->count) return;
    s_slices.fetch_add(1, std::memory_order_relaxed);
    const Snapshot* snap = g_live.load(std::memory_order_acquire);
    if (!snap || snap->entries.empty() || g_off_state < 0) return;
    // Fast skip slices that contain no held entity.
    if (slice->entity_ids && slice->entity_stride >= 4) {
        bool hit = false;
        const auto* base = reinterpret_cast<const uint8_t*>(slice->entity_ids);
        for (uint32_t i = 0; i < slice->count; ++i) {
            uint32_t id = 0;
            std::memcpy(&id, base + static_cast<size_t>(i) * slice->entity_stride, 4);
            if (find_entry(snap->entries, id)) {
                hit = true;
                break;
            }
        }
        if (!hit) return;
    }
    SliceCtx c{slice,           snap,     g_off_state,  g_off_retrigger, g_off_root_motion,
               g_off_numbers,   g_places, g_place_size, g_off_hash,      g_off_value};
    W->game_slice_iterate(slice, &each, &c);
}

// ---- tick ----

bool wraps_api() {
    return W && W->header.size >= offsetof(KilnWorldApi, game_slice_mark) + sizeof(void*) && W->game_program_find &&
           W->game_program_list && W->game_program_wrap && W->game_wrap_info && W->game_slice_iterate && W->game_slice_slot &&
           W->game_slice_mark;
}

bool find_slot(int32_t index) {
    for (int32_t l : {int32_t(KILN_GAME_LIST_WRITE), int32_t(KILN_GAME_LIST_WRITE_OPT)}) {
        KilnStr names[64]{};
        const int32_t n = W->game_program_list(KILN_WORLD_SERVER, index, l, names, 64);
        for (int32_t i = 0; i < n && i < 64; ++i)
            if (sv(names[i]) == kComponent || sv(names[i]) == "keen::ecs::ServerAnimationGraphInput") {
                g_list = l;
                g_slot = i;
                return true;
            }
    }
    return false;
}

bool has_combat_bodies() {
    if (!g_caps || !g_caps->find) return false;
    KilnCapRow row{};
    row.size = sizeof row;
    return g_caps->find(kstr(kBodyRow), &row) == KILN_OK && row.state == KILN_CAP_AVAILABLE;
}

void ask_for_stage() {
    if (!resolve_layout()) {
        set_state(KILN_VILLAGER_BRAINS_FAILED, g_layout_err);
        return;
    }
    if (!wraps_api()) {
        set_state(KILN_VILLAGER_BRAINS_FAILED, "kiln.world has no program wraps here");
        return;
    }
    const int32_t index = W->game_program_find(KILN_WORLD_SERVER, kstr(kProgram));
    if (index < 0) {
        set_state(KILN_VILLAGER_BRAINS_WAITING, "waiting for locomotion_animation in the server world's program directory");
        return;
    }
    if (!find_slot(index)) {
        set_state(KILN_VILLAGER_BRAINS_FAILED, "locomotion_animation does not write ServerAnimationGraphInput on this build");
        return;
    }
    const KilnResult rc = W->game_program_wrap(g_owner, KILN_WORLD_SERVER, index, KILN_WRAP_AFTER, kPriority, &stage, nullptr, &g_wrap);
    if (rc != KILN_OK || !g_wrap) {
        g_wrap = 0;
        set_state(KILN_VILLAGER_BRAINS_FAILED, "kiln.world refused the After stage on locomotion_animation (" + std::to_string(rc) + ")");
        return;
    }
    set_state(KILN_VILLAGER_BRAINS_PENDING, "the After stage on locomotion_animation is pending (applied in the next Pre)");
}

void follow_stage() {
    if (!g_wrap) return;
    KilnGameWrapInfo info{};
    info.size = sizeof info;
    const bool known = W->game_wrap_info(g_wrap, &info) == KILN_OK;
    info.detail[sizeof info.detail - 1] = 0;
    const bool no_view = known && info.state == KILN_WRAP_ACTIVE && info.disabled == KILN_WRAP_OK &&
                         std::strncmp(info.detail, kNoView, sizeof kNoView - 1) == 0;
    if (no_view || s_slot_misses.load(std::memory_order_relaxed)) {
        set_state(KILN_VILLAGER_BRAINS_FAILED,
                  no_view ? std::string("locomotion_animation's After stage: ") + info.detail
                          : "the After stage on locomotion_animation cannot reach ServerAnimationGraphInput");
        return;
    }
    if (!known) return;
    if (info.state == KILN_WRAP_ACTIVE && info.disabled == KILN_WRAP_OK) {
        set_state(KILN_VILLAGER_BRAINS_ACTIVE, "the After stage on locomotion_animation applies held animation states and graph numbers");
    } else if (info.state == KILN_WRAP_PENDING) {
        set_state(KILN_VILLAGER_BRAINS_PENDING, "the After stage on locomotion_animation waits for the next Pre");
    } else {
        set_state(KILN_VILLAGER_BRAINS_FAILED,
                  std::string("kiln.world stopped the After stage on locomotion_animation (") + info.detail + ")");
        g_wrap = 0;
    }
}

void report_row(uint32_t state, uint32_t reason, const std::string& why) {
    if (state == g_row_state && reason == g_row_reason) return;
    g_row_state = state;
    g_row_reason = reason;
    if (g_caps && g_caps->header.size >= offsetof(KilnCapsApi, report) + sizeof(void*) && g_caps->report)
        g_caps->report(g_owner, kstr(kRow), state, reason, kstr(why));
}

// Pre only: a reader of the row may be called back at once. Settled by the first server world that has the program, held or
// not, so a mod can ask before it holds; a stage that breaks later takes the row down.
void settle_row() {
    if (g_state == KILN_VILLAGER_BRAINS_FAILED) {
        report_row(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, "held animation states and graph numbers are not written: " + g_detail);
        return;
    }
    if (g_row_state == KILN_CAP_AVAILABLE || g_row_state == KILN_CAP_UNAVAILABLE) return;
    std::string why;
    if (!resolve_layout()) why = "held animation states and graph numbers: " + g_layout_err;
    else if (!wraps_api()) why = "held animation states and graph numbers: kiln.world has no program wraps here";
    else {
        const int32_t index = W->game_program_find(KILN_WORLD_SERVER, kstr(kProgram));
        if (index < 0) return;  // pending: this world's programs are not listed yet
        if (!find_slot(index)) why = "held animation states and graph numbers: locomotion_animation does not write ServerAnimationGraphInput on this build";
        else if (!resolve_numbers()) why = "held graph numbers (held animation states work): " + g_numbers_err;
    }
    if (why.empty()) report_row(KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, why);
    else report_row(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING, why);
}

void KILN_CALL on_world_ev(const KilnWorldEvent* ev, void*) { anim_state_world_event(ev); }

}  // namespace

void anim_state_init(const KilnApi* api) {
    W = static_cast<const KilnWorldApi*>(api->service(kstr(KILN_WORLD_SERVICE), 1));
    g_caps = static_cast<const KilnCapsApi*>(api->service(kstr(KILN_CAPS_SERVICE), KILN_CAPS_VERSION));
    KilnHandle h = 0;
    if (api->size >= offsetof(KilnApi, subscribe_world) + sizeof(api->subscribe_world) && api->subscribe_world)
        api->subscribe_world(g_owner, &on_world_ev, nullptr, &h);
    report_row(KILN_CAP_PENDING, KILN_CAP_REASON_SESSION, "waits for a server world");
}

// A number the stage had added stays in the creature's places until the next step empties them: note that it is no one's.
static void leave(KilnEntity e, const NumberLayer& l) {
    const uint64_t at = s_slices.load(std::memory_order_relaxed);
    if (at != g_left_at) g_left.clear();
    g_left_at = at;
    if (l.cell->state.load(std::memory_order_relaxed) == KILN_GRAPH_INPUT_APPLIED && l.cell->added.load(std::memory_order_relaxed))
        g_left.push_back(Left{e, l.input});
}

// Drops `owner`'s holds (0: every one) on one creature's numbers; true when one went.
bool drop_numbers(Numbers& n, KilnOwner owner) {
    const size_t before = n.layers.size();
    std::erase_if(n.layers, [&](const NumberLayer& l) {
        if (owner && l.owner != owner) return false;
        leave(g_number_of.at(l.id), l);
        g_number_of.erase(l.id);
        return true;
    });
    return n.layers.size() != before;
}

void anim_state_pre() {
    g_retired.clear();
    if (!world()) return;
    const bool held = !g_holds.empty() || !g_numbers.empty() || !g_restarts.empty();
    if (g_armed < 0) g_armed = (held || has_combat_bodies()) ? 1 : 0;
    else if (g_armed == 0 && held) g_armed = 1;
    if (g_armed != 1) {
        settle_row();
        return;
    }
    if (!g_wrap && g_state != KILN_VILLAGER_BRAINS_FAILED) ask_for_stage();
    if (g_wrap && g_state != KILN_VILLAGER_BRAINS_FAILED) follow_stage();
    settle_row();
    bool dropped = false;
    for (auto it = g_holds.begin(); it != g_holds.end();) {
        if (!still(it->second.who, it->first)) {
            it = g_holds.erase(it);
            dropped = true;
        } else {
            ++it;
        }
    }
    for (auto it = g_numbers.begin(); it != g_numbers.end();) {
        if (still(it->second.who, it->first)) {
            ++it;
            continue;
        }
        drop_numbers(it->second, 0);
        it = g_numbers.erase(it);
        dropped = true;
    }
    for (auto it = g_restarts.begin(); it != g_restarts.end();) {
        // taken by the stage; its creature gone; or nothing will ever take it
        if (it->second.pending->load(std::memory_order_relaxed) == 0 || !still(it->second.who, it->first) ||
            g_state == KILN_VILLAGER_BRAINS_FAILED) {
            it = g_restarts.erase(it);
            dropped = true;
        } else {
            ++it;
        }
    }
    if (dropped) publish();
}

void anim_state_release_owner(KilnOwner owner) {
    if (!owner) return;
    bool any = false;
    for (auto it = g_holds.begin(); it != g_holds.end();) {
        auto& st = it->second.stack;
        const size_t before = st.size();
        std::erase_if(st, [owner](const Layer& l) { return l.owner == owner; });
        any |= st.size() != before;
        if (st.empty()) it = g_holds.erase(it);
        else ++it;
    }
    for (auto it = g_numbers.begin(); it != g_numbers.end();) {
        any |= drop_numbers(it->second, owner);
        if (it->second.layers.empty()) it = g_numbers.erase(it);
        else ++it;
    }
    if (any && on_tick()) publish();
}

void anim_state_world_event(const KilnWorldEvent* ev) {
    if (!ev || ev->kind != KILN_WORLD_SERVER) return;
    if (ev->event == KILN_WORLD_STOPPING) {
        g_holds.clear();
        g_numbers.clear();
        g_restarts.clear();
        g_number_of.clear();
        g_left.clear();
        g_armed = -1;
        publish();
        if (g_state != KILN_VILLAGER_BRAINS_OFF && g_state != KILN_VILLAGER_BRAINS_FAILED)
            set_state(g_wrap ? KILN_VILLAGER_BRAINS_PENDING : KILN_VILLAGER_BRAINS_WAITING,
                      "the server world stops: animation state holds cleared");
    }
}

// The state the creature's graph is in, whoever chose it, once more from its start: one bump of retriggerCount.
static KilnResult restart_shown(KilnOwner owner, KilnEntity e) {
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    if (!entity_exists(e)) return KILN_ERR_NOT_FOUND;
    if (!resolve_layout() || g_off_retrigger < 0) return KILN_ERR_UNAVAILABLE;
    void* locomotion = nullptr;
    if (!seh_template_component(world(), kLocomotion, e, &locomotion) || !locomotion) return KILN_ERR_NOT_FOUND;
    g_armed = 1;
    if (!g_wrap && g_state != KILN_VILLAGER_BRAINS_FAILED) ask_for_stage();
    if (g_wrap && g_state != KILN_VILLAGER_BRAINS_FAILED) follow_stage();
    if (g_state == KILN_VILLAGER_BRAINS_FAILED) return KILN_ERR_UNAVAILABLE;
    g_restarts[e] = Restart{who_is(e), std::make_shared<std::atomic<uint8_t>>(1)};  // asked twice in a step: once
    publish();
    return KILN_OK;
}

KilnResult KILN_CALL anim_state_set_api(KilnOwner owner, KilnEntity e, uint32_t state_id, uint32_t flags) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!world()) return KILN_ERR_UNAVAILABLE;
    if (!owner || !e) return KILN_ERR_INVALID_ARGUMENT;
    if (state_id == 0 && (flags & KILN_ANIM_STATE_RESTART_SHOWN)) return restart_shown(owner, e);
    if (state_id == 0) {
        auto it = g_holds.find(e);
        if (it != g_holds.end()) {
            auto& st = it->second.stack;
            const size_t before = st.size();
            std::erase_if(st, [owner](const Layer& l) { return l.owner == owner; });
            const bool changed = st.size() != before;
            if (st.empty()) g_holds.erase(it);
            if (changed) publish();
        }
        return KILN_OK;
    }
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    if (!entity_exists(e)) return KILN_ERR_NOT_FOUND;
    if (!resolve_layout()) return KILN_ERR_UNAVAILABLE;
    g_armed = 1;
    if (!g_wrap && g_state != KILN_VILLAGER_BRAINS_FAILED) ask_for_stage();
    if (g_wrap && g_state != KILN_VILLAGER_BRAINS_FAILED) follow_stage();
    if (g_state == KILN_VILLAGER_BRAINS_FAILED) return KILN_ERR_UNAVAILABLE;
    if (const auto it = g_holds.find(e); it != g_holds.end() && !still(it->second.who, e)) g_holds.erase(it);
    auto& h = g_holds[e];
    if (h.stack.empty()) h.who = who_is(e);
    std::erase_if(h.stack, [owner](const Layer& l) { return l.owner == owner; });
    auto pending = (flags & KILN_ANIM_STATE_RETRIGGER) ? std::make_shared<std::atomic<uint8_t>>(1) : nullptr;
    h.stack.push_back(Layer{owner, state_id, std::move(pending)});
    publish();
    return KILN_OK;
}

KilnResult KILN_CALL anim_state_get_api(KilnEntity e, uint32_t* out_state_id) {
    if (!out_state_id || !e) return KILN_ERR_INVALID_ARGUMENT;
    *out_state_id = 0;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!world()) return KILN_ERR_UNAVAILABLE;
    auto it = g_holds.find(e);
    if (it != g_holds.end() && !it->second.stack.empty()) *out_state_id = it->second.stack.back().state_id;
    return KILN_OK;
}

KilnResult KILN_CALL anim_state_status_api(KilnAnimStateStatus* out) {
    if (!out || out->size < 8) return KILN_ERR_INVALID_ARGUMENT;
    KilnAnimStateStatus s{};
    s.size = sizeof s;
    s.state = s_state.load(std::memory_order_relaxed);
    s.held = s_held.load(std::memory_order_relaxed);
    s.slices = s_slices.load(std::memory_order_relaxed);
    s.writes = s_writes.load(std::memory_order_relaxed);
    s.retriggers = s_retriggers.load(std::memory_order_relaxed);
    {
        std::lock_guard lock(g_detail_mu);
        std::snprintf(s.detail, sizeof s.detail, "%s", g_detail.c_str());
    }
    const uint32_t keep = out->size;
    std::memcpy(out, &s, std::min<size_t>(keep, sizeof s));
    out->size = keep;
    return KILN_OK;
}

// ---- graph numbers ----

namespace {

// The hold `owner` holds as `id`, with its creature; null: released, its creature gone, or another owner's.
NumberLayer* number_hold(KilnOwner owner, uint64_t id) {
    const auto of = g_number_of.find(id);
    if (of == g_number_of.end()) return nullptr;
    for (NumberLayer& l : g_numbers.at(of->second).layers)
        if (l.id == id) return l.owner == owner ? &l : nullptr;
    return nullptr;
}

// The creature's ServerAnimationGraphInput as the last step left it (tick: no slice runs); null without one.
const uint8_t* graph_input_of(KilnEntity e, uint64_t need) {
    uint32_t size = 0;
    const auto* d = static_cast<const uint8_t*>(component(e, H::ServerAnimInput, &size));
    return d && (!size || need <= size) ? d : nullptr;
}

// The ids the creature's graph has now, then those held for it: no more than the graph has places.
bool place_free(KilnEntity e, const uint8_t* d, uint32_t input) {
    std::unordered_set<uint32_t> ids;
    for (uint32_t i = 0; i < g_places; ++i) {
        uint32_t hash = 0;
        std::memcpy(&hash, d + g_off_numbers + static_cast<size_t>(i) * g_place_size + g_off_hash, 4);
        if (!hash) break;
        ids.insert(hash);
    }
    if (g_left_at == s_slices.load(std::memory_order_relaxed))
        for (const Left& l : g_left)
            if (l.entity == e) ids.erase(l.input);
    if (const auto it = g_numbers.find(e); it != g_numbers.end())
        for (const NumberLayer& l : it->second.layers) ids.insert(l.input);
    ids.insert(input);
    return ids.size() <= g_places;
}

uint64_t numbers_end() { return static_cast<uint64_t>(g_off_numbers) + uint64_t{g_places} * g_place_size; }

}  // namespace

KilnResult KILN_CALL graph_input_hold_api(KilnOwner owner, KilnEntity e, uint32_t input, float value, int32_t priority,
                                          uint64_t* out_hold, KilnStr* out_reason) {
    auto no = [&](KilnResult rc, const char* why) {
        if (out_reason) *out_reason = kstr(why);  // literals and g_refused: they outlive the call
        return rc;
    };
    if (out_hold) *out_hold = 0;
    if (out_reason) *out_reason = KilnStr{"", 0};
    if (!owner || !e || !input || !out_hold) return no(KILN_ERR_INVALID_ARGUMENT, "owner, creature and number id must not be 0");
    if (!std::isfinite(value)) return no(KILN_ERR_INVALID_ARGUMENT, "the value must be a finite number");
    if (!on_tick()) return no(KILN_ERR_WRONG_THREAD, "call on the server tick");
    if (!world()) return no(KILN_ERR_UNAVAILABLE, "there is no server world here");
    if (kiln::retire::gone(owner)) return no(KILN_ERR_REVOKED, "the mod has unloaded");
    if (!entity_exists(e)) return no(KILN_ERR_NOT_FOUND, "no such creature");
    if (!resolve_numbers()) return no(KILN_ERR_UNAVAILABLE, "graph numbers are not available on this game build (kiln.log)");
    const uint8_t* d = graph_input_of(e, numbers_end());
    if (!d) return no(KILN_ERR_NOT_FOUND, "this body has no animation graph");
    void* locomotion = nullptr;
    if (!seh_template_component(world(), kLocomotion, e, &locomotion) || !locomotion)
        return no(KILN_ERR_NOT_FOUND, "the game gives this body's graph no numbers: it does not move by itself (no Locomotion)");
    g_armed = 1;
    if (!g_wrap && g_state != KILN_VILLAGER_BRAINS_FAILED) ask_for_stage();
    if (g_wrap && g_state != KILN_VILLAGER_BRAINS_FAILED) follow_stage();
    if (g_state == KILN_VILLAGER_BRAINS_FAILED)
        return no(KILN_ERR_UNAVAILABLE, "graph numbers are not available on this game build (kiln.log)");
    if (const auto it = g_numbers.find(e); it != g_numbers.end() && !still(it->second.who, e)) {
        drop_numbers(it->second, 0);  // an earlier creature's, under the same id
        g_numbers.erase(it);
        publish();
    }
    if (!place_free(e, d, input))
        return no(KILN_ERR_BUFFER_TOO_SMALL,
                  "no place free: the numbers of the game and of mods already fill every place of this creature's graph");
    auto cell = std::make_shared<Cell>();
    cell->bits.store(std::bit_cast<uint32_t>(value), std::memory_order_relaxed);
    Numbers& n = g_numbers[e];
    if (n.layers.empty()) {
        n.who = who_is(e);
        n.player = component(e, H::PlayerState, nullptr) != nullptr;
    }
    const uint64_t id = g_next_number++;
    n.layers.push_back(NumberLayer{id, owner, input, priority, std::move(cell)});
    g_number_of.emplace(id, e);
    publish();
    *out_hold = id;
    return KILN_OK;
}

KilnResult KILN_CALL graph_input_set_api(KilnOwner owner, uint64_t hold, float value) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!std::isfinite(value)) return KILN_ERR_INVALID_ARGUMENT;
    NumberLayer* l = number_hold(owner, hold);
    if (!l) return KILN_ERR_NOT_FOUND;
    l->cell->bits.store(std::bit_cast<uint32_t>(value), std::memory_order_relaxed);
    return KILN_OK;
}

KilnResult KILN_CALL graph_input_release_api(KilnOwner owner, uint64_t hold) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!number_hold(owner, hold)) return KILN_ERR_NOT_FOUND;
    const KilnEntity e = g_number_of.at(hold);
    Numbers& n = g_numbers.at(e);
    std::erase_if(n.layers, [&](const NumberLayer& l) {
        if (l.id != hold) return false;
        leave(e, l);
        return true;
    });
    g_number_of.erase(hold);
    if (n.layers.empty()) g_numbers.erase(e);
    publish();
    return KILN_OK;
}

KilnResult KILN_CALL graph_input_hold_state_api(KilnOwner owner, uint64_t hold, uint32_t* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    *out = KILN_GRAPH_INPUT_WAITING;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    const NumberLayer* l = number_hold(owner, hold);
    if (!l) return KILN_ERR_NOT_FOUND;
    if (g_state == KILN_VILLAGER_BRAINS_FAILED) return KILN_ERR_UNAVAILABLE;  // the stage broke: nothing is written any more
    *out = l->cell->state.load(std::memory_order_relaxed);
    return KILN_OK;
}

KilnResult KILN_CALL graph_input_get_api(KilnEntity e, uint32_t input, float* out_value) {
    if (!out_value || !e || !input) return KILN_ERR_INVALID_ARGUMENT;
    *out_value = 0;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!world() || !resolve_numbers()) return KILN_ERR_UNAVAILABLE;
    const uint8_t* d = graph_input_of(e, numbers_end());
    if (!d) return KILN_ERR_NOT_FOUND;
    for (uint32_t i = 0; i < g_places; ++i) {
        const uint8_t* place = d + g_off_numbers + static_cast<size_t>(i) * g_place_size;
        uint32_t hash = 0;
        std::memcpy(&hash, place + g_off_hash, 4);
        if (!hash) break;
        if (hash != input) continue;
        std::memcpy(out_value, place + g_off_value, 4);
        return KILN_OK;
    }
    return KILN_ERR_NOT_FOUND;
}

KilnResult KILN_CALL graph_state_get_api(KilnEntity e, uint32_t* out_state_id) {
    if (!out_state_id || !e) return KILN_ERR_INVALID_ARGUMENT;
    *out_state_id = 0;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!world() || !resolve_layout()) return KILN_ERR_UNAVAILABLE;
    const uint8_t* d = graph_input_of(e, static_cast<uint64_t>(g_off_state) + 4);
    if (!d) return KILN_ERR_NOT_FOUND;
    std::memcpy(out_state_id, d + g_off_state, 4);
    return KILN_OK;
}

KilnResult KILN_CALL graph_of_api(KilnEntity e, KilnGuid* out) {
    if (!out || !e) return KILN_ERR_INVALID_ARGUMENT;
    std::memset(out, 0, sizeof *out);
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!world()) return KILN_ERR_UNAVAILABLE;
    TypeInfo t;
    std::string err;
    uint32_t off = 0, size = 0;
    if (!type_info("keen::ecs::AnimationGraphResourceComponent2", &t, &err) || !field_layout(t, "animationGraph", &off, &size) ||
        size != sizeof(out->b))
        return KILN_ERR_UNAVAILABLE;
    void* p = nullptr;
    if (!seh_template_component(world(), kGraphTemplate, e, &p) || !p || !seh_read(static_cast<uint8_t*>(p) + off, out->b, size))
        return KILN_ERR_NOT_FOUND;
    return KILN_OK;
}

}  // namespace kcr
