// SPDX-License-Identifier: MIT
// gate: binder playerState (knowledge; grant / revoke are front-ends that tell the Gate)
// kiln.knowledge v1 (kiln_knowledge.h; usage docs/kiln/services/knowledge.md, evidence docs/re/quests.md and
// docs/re/creatures.md section 7, symbols sigdb/symbols/{server,client}.d/quests.json).
//
//  - Reads (tick thread, Pre/Post): the knowledge registry's world map and player blocks (open hash maps id -> u64
//    state) with the game's own lookup (KnowledgeIndex) and the static objects of GameKnowledgeResource with the
//    game's StaticWorldFind / StaticPlayerFind.
//  - Changes: a detour on the game's queue apply (KnowledgeApplyQueue, called once per step by
//    update_knowledge_system_server, a barrier program: nothing else runs meanwhile). After the game's own queue,
//    Kiln's requests run in order: grants through the game's per-operation apply (KnowledgeApplyOp: XP, analytics,
//    change list, version), revokes / sets as direct writes of the same three things. Results are completed there and
//    delivered in Post.
//  - Change events: in Post the change lists of this step (cleared by the game at the start of its next apply) are
//    diffed against Kiln's shadow copy of each map.
//  - Program kiln_knowledge (kiln.world, SYSTEM, events_in ServerSelectDialogOptionEvent): dialogue select / stop
//    events; the fallback grant push when the detour is off.
//  - Security (opt-in, kiln/config/knowledge.json): mid hooks before the push of the client's TriggerKnowledgeAction
//    (handle_knowledge_trigger_input) and after FindDialogLine in unlock_knowledge_from_dialog_option_input. A held
//    operation is neutralised in place (id 0, which the game drops) and decided in Post.
//  - Shared progression (0.2.0-dev.32.13; share_core.h): grants without the knowledge's XP (the step's pending XP list cut
//    back after the game's apply), the static objects' lists, catch-ups (a player raised to a set of values, a bounded
//    number of grants per step inside the same detour) and the experience guard (a detour on the per-player apply,
//    installed at its first use, that takes chosen ids' XP back out).
//  - Every call into the game and every read of its memory is SEH-guarded; a fault turns that part off (logged).
#include <windows.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <bit>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <deque>
#include <filesystem>
#include <fstream>
#include <map>
#include <mutex>
#include <string>
#include <string_view>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include "knowledge_internal.h"
#include "questbuild.h"
#include "share_core.h"
#include "../../core/src/owners_internal.h"
#include "../../core/src/tick_post_internal.h"
#include "../players/kiln_players_gate_internal.h"  // the Gate's playerState is told a player's grants and revokes (G8)
#include "../../core/src/entity_stamp.h"
#include "kiln_knowledge_internal.h"
#include "../players/progression_internal.h"  // kiln.progression is told quest rewards (kf-quest-xp)
#include "game_functions/players.g.h"
#include "game_functions/quests.g.h"
#include "game_functions/world.g.h"
#include "nlohmann/json.hpp"
#include "kiln_hook.hpp"
#include "services/kiln_caps.h"
#include "services/kiln_world.h"

namespace kiln::survivors {
void survivors_main(const KilnApi* api, KilnOwner owner);  // survivors.cpp
void survivors_ready();
}  // namespace kiln::survivors

namespace kiln::knowledge {

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;

void logf(int level, const char* fmt, ...) {
    if (!g_api) return;
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (n < 0) return;
    if (n > static_cast<int>(sizeof buf) - 1) n = sizeof buf - 1;
    g_api->log(g_owner, level, KilnStr{buf, static_cast<size_t>(n)});
}

bool copy_guarded(void* dst, const void* src, size_t n) {
    if (!src) return false;
    __try {
        std::memcpy(dst, src, n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// Where a BlobArray header keeps its count: sigdb quests/blob.count (the game's StaticWorldFind / StaticPlayerFind read
// it there), set by load_layout; 0 until then, or when it did not resolve: nothing reads a BlobArray. No sigdb feature
// takes it: each reader is off alone without it (the object lists here, the layout parts through questbuild's Layout).
namespace {
uint32_t g_blob_count = 0;
}
bool blob(uintptr_t field, uintptr_t* base, uint32_t* count) {
    int32_t rel = 0;
    uint32_t n = 0;
    if (!g_blob_count || !rd(field, &rel) || !rd(field + g_blob_count, &n)) return false;
    *count = n;
    *base = rel ? field + static_cast<intptr_t>(rel) : 0;
    return true;
}

namespace {

namespace gf = kiln::gate::functions;

static_assert(sizeof(KilnKnowledgeInfo) == 28 && sizeof(KilnKnowledgeState) == 32 && sizeof(KilnKnowledgeResult) == 184 &&
              sizeof(KilnKnowledgeRequest) == 40 && sizeof(KilnKnowledgeQuery) == 12 && sizeof(KilnKnowledgeName) == 32 &&
              sizeof(KilnJournalQuest) == 64 && sizeof(KilnJournalStep) == 56 && sizeof(KilnKnowledgeNpc) == 36 &&
              sizeof(KilnKnowledgeEvent) == 64 && sizeof(KilnKnowledgeOp) == 16 && sizeof(KilnKnowledgeSettings) == 20 &&
              sizeof(KilnKnowledgeStatus) == 296 && sizeof(KilnKnowledgeCatchUpRequest) == 32 &&
              sizeof(KilnKnowledgeCatchUpStatus) == 200 && sizeof(KilnKnowledgeShareStatus) == 232 &&
              offsetof(KilnKnowledgeShareStatus, guard_ready) == 224 &&
              offsetof(KilnKnowledgeShareStatus, withheld_events) == 225 && offsetof(KilnKnowledgeResult, experience) == 41 &&
              offsetof(KilnKnowledgeResult, step) == 48);

const KilnWorldApi* W = nullptr;

// ------------------------------------------------------------------------------------------- the game ---------
bool g_world_find_ok = false, g_player_find_ok = false, g_apply_player_ok = false;

struct Layout {
    int64_t system = -1;  // G38Knowledge -> registry
    int64_t reg_data = -1, data_resource = -1, data_player_map = -1, static_type = -1, static_flags = -1;
    int64_t world_map = -1, world_cap = -1, world_values = -1, world_bits = -1, world_count = -1, world_keys = -1,
            world_dirty = -1, world_changes = -1, world_version = -1;
    int64_t single = -1, blocks = -1, block_valid = -1, block_cap = -1, block_values = -1, block_bits = -1,
            block_count = -1, block_keys = -1, block_changes = -1, block_version = -1, block_dirty = -1, stride = 0;
    int64_t list_count = -1, list_entry = 16;
    int64_t queue_count = -1, queue_cap = 2048;
    int64_t npcdialog_resource = -1, input_knowledge = -1;
    // event queue of a program (combat/evq.*, the engine's generic layout)
    int64_t evq_first = -1, evq_blocks = -1, evq_count = -1, evq_next = -1, evq_shift = -1;
    // shared progression: the pending XP list (the apply's third argument + xp_list) and the static maps' id lists
    int64_t xp_list = -1, xplist_count = -1, xplist_cap = -1, static_keys = -1;
    // quest rewards: the helper's resolved list, {source u8, ..., amount u32} entries
    int64_t quest_amount = -1, quest_stride = -1;
} L;

// What works (set in main / per world; read anywhere).
std::atomic<bool> g_know_ok{false}, g_changes_ok{false}, g_journal_ok{false}, g_npc_ok{false}, g_dialogue_ok{false},
    g_input_ok{false}, g_program_ok{false}, g_world_ok{false}, g_xp_ok{false}, g_objects_ok{false};
std::atomic<bool> g_changes_loaded{false};  // quests.changes resolved and its detour went in (a later false = a fault)
const char* g_objects_off = "feature quests.objects is off on this build: no object lists";  // why, set in main
std::mutex g_mu;          // reason, results, pending, events, held
std::string g_reason;

void set_reason(const char* fmt, ...) {
    char buf[160];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    {
        std::lock_guard lock(g_mu);
        if (g_reason.empty()) g_reason = buf;
    }
    KW("%s", buf);
}

// ------------------------------------------------------------------------------------------- guarded calls ----
uint64_t g_index(const void* map, uint32_t id) {
    const auto r = gf::players::knowledgeIndex::call(g_owner, const_cast<void*>(map), &id);
    return r.ok() ? r.value : ~0ull;
}
bool g_push(void* queue, const void* op16) {
    const auto r = gf::players::knowledgeQueuePush::call(g_owner, queue, const_cast<void*>(op16));
    return r.ok() && r.value;
}
uint32_t g_context(uint32_t entity) {
    const auto r = gf::players::knowledgePlayerContext::call(g_owner, entity);
    return r.ok() ? r.value : 0u;
}
bool g_apply_op(void* reg, void* sink, const void* op16) {
    return gf::quests::knowledgeApplyOp::call(g_owner, reg, sink, const_cast<void*>(op16)).ok();
}
bool g_list_append(void* list, uint32_t id, uint64_t state) {
    return gf::quests::changeListAppend::call(g_owner, list, id, state).ok();
}
bool g_store(void* map, uint32_t id, uint64_t state) {
    const auto r = gf::quests::blockStore::call(g_owner, map, &id, &state);
    return r.ok() && r.value;
}
// 0 ok, else the game's error byte (0x100 = fault, 0x101 = the query does not encode: the build's KnowledgeQueryData
// layout did not read, or a kind is none of Kiln's). The query goes to the game in its layout and numbers, by name.
int g_query_eval(void* know, const KilnKnowledgeQuery* q, uint32_t player, uint32_t mode, uint8_t* result) {
    alignas(8) uint8_t q12[64] = {};
    if (!qb::encode_query(qb::layout(), qb::Query{q->id, q->compare_value, q->compare, q->type, q->player_only}, q12, sizeof q12))
        return 0x101;
    alignas(8) uint8_t out[16] = {};
    alignas(8) uint8_t opts[8] = {};
    std::memcpy(opts, &mode, 4);
    opts[4] = mode != 0 ? 1 : 0;
    if (!gf::quests::queryEval::call(g_owner, out, know, q12, player, opts).ok()) return 0x100;
    *result = out[8];
    return out[0];
}
uint32_t g_program_entity(void* ctx) {
    uint32_t tmp = 0;
    const auto r = gf::world::currentEntityId::call(g_owner, ctx, &tmp);
    if (!r.ok() || !r.value) return 0;
    uint32_t out = 0;
    return rd(reinterpret_cast<uintptr_t>(r.value), &out) ? out : 0;
}
template <class T>
bool wr(uintptr_t a, const T& v) {
    if (!a) return false;
    __try {
        *reinterpret_cast<T*>(a) = v;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// ------------------------------------------------------------------------------------------- world ------------
struct World {
    uintptr_t world = 0;
    uintptr_t g38 = 0, reg = 0, queue = 0, journal = 0, npcreg = 0;
    uintptr_t resource = 0;  // GameKnowledgeResource
    uint32_t world_objects = 0, player_objects = 0;
    bool looked = false;
} g_w;  // tick thread; reg/resource also read from other threads (set once per world, before use)
std::atomic<uintptr_t> g_reg_any{0}, g_res_any{0};
std::atomic<uint64_t> g_step{0};

uintptr_t player_block(uintptr_t reg, KilnEntity e, bool need_valid = true) {
    if (!reg || e == 0 || e > 1023) return 0;
    uintptr_t blocks = 0;
    uint64_t n = 0;
    uint8_t single = 0, valid = 0;
    if (!rd(reg + L.single, &single) || !rd(reg + L.blocks, &blocks) || !blocks || !rd(reg + L.blocks + 8, &n)) return 0;
    const uint64_t i = single ? 0 : e - 1;
    if (i >= n || n > 64) return 0;
    const uintptr_t b = blocks + i * static_cast<uintptr_t>(L.stride);
    if (need_valid && (!rd(b + L.block_valid, &valid) || !valid)) return 0;
    return b;
}
uint32_t block_count(uintptr_t reg) {
    uint64_t n = 0;
    uint8_t single = 0;
    if (!reg || !rd(reg + L.blocks + 8, &n) || n > 64) return 0;
    rd(reg + L.single, &single);
    return single ? 1u : static_cast<uint32_t>(n);
}

// A map view: base = the struct KnowledgeIndex takes; cap / values / bits / keys / count at fixed offsets from it (the
// world map at reg + world_map has the block layout: checked at setup).
struct MapView {
    uintptr_t base = 0;
    uintptr_t changes = 0, version = 0, dirty = 0;
    uint8_t dirty_value = 0;
};
MapView map_of(uintptr_t reg, KilnEntity target) {
    MapView m;
    if (!reg) return m;
    if (target == 0) {
        m.base = reg + L.world_map;
        m.changes = reg + L.world_changes;
        m.version = reg + L.world_version;
        m.dirty = reg + L.world_dirty;
        m.dirty_value = 2;
        return m;
    }
    const uintptr_t b = player_block(reg, target);
    if (!b) return m;
    m.base = b;
    m.changes = b + L.block_changes;
    m.version = b + L.block_version;
    m.dirty = b + L.block_dirty;
    m.dirty_value = 0;
    return m;
}
// state of `id` in map (0xff00000000 for an id without an entry); false on a fault
bool map_state(const MapView& m, uint32_t id, uint64_t* state, bool* present) {
    *present = false;
    *state = 0xff00000000ull;
    if (!m.base) return false;
    const uint64_t i = g_index(reinterpret_cast<const void*>(m.base), id);
    uint64_t cap = 0;
    uintptr_t values = 0;
    if (i == ~0ull || !rd(m.base + L.block_cap, &cap) || !rd(m.base + L.block_values, &values)) return false;
    if (i >= cap) return true;
    *present = true;
    return rd(values + i * 8, state);
}
// every set entry (calls fn(id, state)); false on a fault
template <class Fn>
bool map_each(uintptr_t base, Fn&& fn) {
    uint64_t cap = 0;
    uintptr_t bits = 0, keys = 0, values = 0;
    if (!rd(base + L.block_cap, &cap) || !rd(base + L.block_bits, &bits) || !rd(base + L.block_keys, &keys) ||
        !rd(base + L.block_values, &values) || cap > (1ull << 24) || !bits || !keys || !values)
        return false;
    std::vector<uint64_t> word((cap + 63) / 64);
    if (!word.empty() && !copy_guarded(word.data(), reinterpret_cast<const void*>(bits), word.size() * 8)) return false;
    std::vector<uint32_t> k;
    std::vector<uint64_t> v;
    for (uint64_t w = 0; w < word.size(); ++w) {
        uint64_t x = word[w];
        while (x) {
            const unsigned b = static_cast<unsigned>(std::countr_zero(x));
            x &= x - 1;
            const uint64_t i = w * 64 + b;
            if (i >= cap) break;
            uint32_t id = 0;
            uint64_t st = 0;
            if (!rd(keys + i * 4, &id) || !rd(values + i * 8, &st)) return false;
            fn(id, st);
        }
    }
    return true;
}

// The static objects (GameKnowledgeResource maps). Any thread (the resource is read-only data).
const uint8_t* world_object(uint32_t id) {
    const uintptr_t res = g_res_any.load(std::memory_order_acquire);
    if (!res || !g_world_find_ok) return nullptr;
    const auto r = gf::quests::staticWorldFind::call(g_owner, reinterpret_cast<void*>(res), id);
    return r.ok() ? static_cast<const uint8_t*>(r.value) : nullptr;
}
const uint8_t* player_object(uint32_t id) {
    const uintptr_t res = g_res_any.load(std::memory_order_acquire);
    if (!res || !g_player_find_ok) return nullptr;
    const auto r = gf::quests::staticPlayerFind::call(g_owner, reinterpret_cast<void*>(res + L.data_player_map), id);
    return r.ok() ? static_cast<const uint8_t*>(r.value) : nullptr;
}
uint8_t object_type(const uint8_t* o) {
    uint8_t t = KILN_KNOW_NONE;
    return o && rd(reinterpret_cast<uintptr_t>(o) + L.static_type, &t) ? t : KILN_KNOW_NONE;
}
uint32_t object_flags(const uint8_t* o) {
    uint32_t f = 0;
    return o && rd(reinterpret_cast<uintptr_t>(o) + L.static_flags, &f) ? f : 0;
}
// list_states (kf-api-fixes): the type of target's static object of id (the world's for target 0, else the player's, as
// world_object / player_object find it), and why it is not known: no such object of that target in this build, or the
// static objects (or the type) did not read.
uint8_t listed_type(KilnEntity target, uint32_t id, uint8_t* why) {
    *why = KILN_KNOW_TYPE_UNREAD;
    const uintptr_t res = g_res_any.load(std::memory_order_acquire);
    if (!res || (target ? !g_player_find_ok : !g_world_find_ok)) return KILN_KNOW_NONE;
    const auto r = target
        ? gf::quests::staticPlayerFind::call(g_owner, reinterpret_cast<void*>(res + L.data_player_map), id)
        : gf::quests::staticWorldFind::call(g_owner, reinterpret_cast<void*>(res), id);
    if (!r.ok()) return KILN_KNOW_NONE;
    const auto* o = static_cast<const uint8_t*>(r.value);
    if (!o) {
        *why = KILN_KNOW_TYPE_NO_OBJECT;
        return KILN_KNOW_NONE;
    }
    uint8_t t = KILN_KNOW_NONE;
    if (!rd(reinterpret_cast<uintptr_t>(o) + L.static_type, &t) || t == KILN_KNOW_NONE) return KILN_KNOW_NONE;
    *why = KILN_KNOW_TYPE_READ;
    return t;
}

KilnResult fill_info(uint32_t id, KilnKnowledgeInfo* out) {
    KilnKnowledgeInfo i{};
    i.size = sizeof i;
    i.id = id;
    i.world_type = i.player_type = KILN_KNOW_NONE;
    // the objects' other fields with the build's layout (questbuild.h, by name); off: only type and flags are answered
    const qb::Layout& Q = qb::layout();
    uint8_t b[64] = {};
    const bool fields = Q.has(qb::kPartKnowledge) && Q.world_obj <= sizeof b && Q.player_obj <= sizeof b;
    if (const uint8_t* w = world_object(id)) {
        i.flags |= KILN_KNOW_WORLD;
        i.world_type = object_type(w);
        i.world_flags = object_flags(w);
        if (fields && copy_guarded(b, w, Q.world_obj)) {
            if (b[Q.obj_analytics]) i.flags |= KILN_KNOW_ANALYTICS;
            if (b[Q.obj_twin]) i.flags |= KILN_KNOW_TWIN;
        }
    }
    if (const uint8_t* p = player_object(id)) {
        i.flags |= KILN_KNOW_PLAYER;
        i.player_type = object_type(p);
        i.player_flags = object_flags(p);
        if (fields && copy_guarded(b, p, Q.player_obj)) {
            if (b[Q.obj_analytics]) i.flags |= KILN_KNOW_ANALYTICS;
            std::memcpy(&i.experience_id, b + Q.obj_xp, 4);
            i.skill_points = b[Q.obj_skill_points];
            if (i.experience_id) i.flags |= KILN_KNOW_EXPERIENCE;
            if (i.skill_points) i.flags |= KILN_KNOW_SKILL_POINTS;
        }
    }
    const uint32_t size = out->size ? std::min<uint32_t>(out->size, sizeof i) : sizeof i;
    std::memcpy(out, &i, size);
    out->size = size;
    return i.flags ? KILN_OK : KILN_ERR_NOT_FOUND;
}

// ------------------------------------------------------------------------------------------- events -----------
constexpr size_t kRing = 4096;
std::array<KilnKnowledgeEvent, kRing> g_ring{};
std::atomic<uint64_t> g_seq{0};
std::atomic<uint64_t> c_changes{0}, c_client{0}, c_vetoed{0}, c_dlg{0}, c_held{0}, c_dropped{0}, c_submitted{0},
    c_applied{0}, c_failed{0};
std::atomic<uint32_t> g_queue_max{0};

void emit(KilnKnowledgeEvent e) {  // caller holds g_mu
    e.seq = g_seq.load() + 1;
    e.step = e.step ? e.step : g_step.load();
    g_ring[e.seq % kRing] = e;
    g_seq.store(e.seq);
}
}  // namespace

void knowledge_reason(const std::string& text) {
    std::lock_guard lock(g_mu);
    if (g_reason.empty()) g_reason = text.substr(0, 159);
}

void emit_roster_change(uint32_t kind, uint32_t generation, uint32_t npc_id, uint8_t before, uint8_t after, uint16_t version,
                        uint64_t revision, uint64_t step) {
    KilnKnowledgeEvent e{};
    e.kind = KILN_KNOW_EVENT_ROSTER;
    e.target = kind;
    e.npc = generation;
    e.id = npc_id;
    e.old_value = before;
    e.new_value = after;
    e.extra = version;
    e.request = revision;
    e.step = step ? step : 1;
    std::lock_guard lock(g_mu);
    emit(e);
}

namespace {

// ------------------------------------------------------------------------------------------- requests ---------
// The character's stay on a player entity: the entity is the player slot's, so the next character to join can have the same
// one a step later. A change asked for one character is never made for the next. 0: kiln.players knows no one there
kiln::entitystamp::Source g_stamps;
uint64_t session_of(KilnEntity target) {
    uint64_t stamp = 0;
    return target && g_stamps.now(target, kiln::entitystamp::kPlayers, &stamp) ? stamp : 0;
}

struct Req {
    uint64_t id = 0;
    KilnOwner owner = 0;     // who asked (the Gate's playerState is told a player's grant or revoke: lane G8)
    KilnKnowledgeRequest r{};
    uint64_t submitted = 0;  // step
    uint64_t session = 0;    // the character it was asked for (session_of; 0: the world's, or not known)
    uint8_t type = KILN_KNOW_NONE;
    bool character_left() const { return session && session_of(r.target) != session; }
};
std::deque<Req> g_pending;                  // guarded by g_mu
std::atomic<uint32_t> g_pending_count{0};
std::atomic<uint32_t> g_apply_in_flight{0};  // non-zero between popping g_pending and publishing g_done
std::atomic<uint64_t> g_next_req{1};
struct Done {
    KilnKnowledgeResult res{};
    KilnOwner owner = 0;     // the request's (Req::owner)
    uint32_t value = 0;      // the request's value
    uint64_t session = 0;    // the request's (Req::session)
    KilnKnowledgeDoneFn cb = nullptr;
    void* user = nullptr;
    bool game = false;       // the game's own grant, no request: only told to the Gate (g_tell_game)
};
std::vector<Done> g_done;                   // applied in the detour, delivered in Post (g_mu)
std::atomic<uint32_t> g_done_count{0};
std::atomic<bool> g_tell_game{false};       // the Gate's playerState asks for the game's own grants (kiln.internal.knowledge)
std::deque<KilnKnowledgeResult> g_results;  // the last 256 (g_mu)
std::unordered_map<uint64_t, uint64_t> g_sources;  // (target << 32 | id) -> request, this step's applies (g_mu)
std::atomic<uint32_t> g_sources_count{0};
std::atomic<bool> g_events_observed{false};  // true once any caller polls events/last_seq or enables listen()
std::atomic<bool> g_catalog_built{false};    // cached catalog_ready() for lock-free Post gating
std::atomic<bool> g_rows_on{true}, g_xp_rows_on{true}, g_quest_rows_on{true};
std::atomic<uint64_t> g_detour_runs{0}, g_last_detour_step{0};
// The game's knowledge update has run in this world. It starts when the world runs (lab: step ~270 of a world whose
// first step was ~12 s earlier), after the save was parsed: before that the maps are empty and changes wait.
std::atomic<bool> g_applying{false};
constexpr uint64_t kApplyWait = 50;      // steps a request may wait for an apply in a running world
constexpr uint64_t kLoadWait = 15000;    // ... while the world is still loading (about 10 minutes)
void baseline_world(uintptr_t reg);

void res_reason(KilnKnowledgeResult& r, const char* fmt, ...) {
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(r.reason, sizeof r.reason, fmt, ap);
    va_end(ap);
}

// The value a grant / revoke / set leads to (from the merge rules of 0x99dc90), for checks and results.
uint64_t new_state(uint32_t op, uint8_t type, uint64_t old, uint32_t value) {
    const uint32_t lo = static_cast<uint32_t>(old);
    uint64_t hi = old & 0xffffffff00000000ull;
    switch (op) {
    case KILN_KNOW_OP_REVOKE:
        if (type == KILN_KNOW_FLAGS && value != KILN_KNOW_ALL) {
            const uint32_t bit = 1u << (value & 31);
            if (value < 8) hi |= static_cast<uint64_t>(bit) << 32;
            return hi | (lo & ~bit);
        }
        return 0xff00000000ull;
    case KILN_KNOW_OP_SET:
        return value ? (hi | value) : 0xff00000000ull;
    default:
        return old;
    }
}

// ------------------------------------------------------------------------------------------- XP of a grant ----
// The step's pending XP list: the apply's third argument (`sink`) + xp.list -> {data, count, capacity, grow}. The
// per-player apply appends one {player, experienceGainId} entry for a player object with an experienceGainId whose value
// changed (docs/re/quests.md 2.5); the game pays the list later in its knowledge update, after its query triggers.
// Cutting the count back right after one apply takes exactly that apply's entries out (entries before it stay).
std::atomic<uint64_t> g_xp_dropped{0}, g_xp_withheld{0};
std::atomic<bool> g_xp_faulted{false};
void guard_off(const char* why);  // the experience guard's ids go (experience guard, below)
void xp_fault() {
    g_xp_faulted = true;
    g_xp_ok = false;  // only XP suppression is off; ordinary knowledge grants and catch-ups keep working
    guard_off("the pending XP list could not be validated or safely cut");  // the guard needs it: nothing is withheld
}
// The game's apply faulted under one of Kiln's grants: the in-step apply is off (grants go through the queue, no
// catch-ups), and with it the guard (ShareStatus.guard needs the in-step apply).
void changes_fault() {
    g_changes_ok = false;
    guard_off("the game's knowledge apply faulted");
}
struct XpMark {
    void* sink = nullptr;
    uintptr_t list = 0;
    uint64_t count = 0;
    bool ok = false;
};
XpMark xp_mark(void* sink) {
    XpMark m;
    m.sink = sink;
    if (!g_xp_ok.load(std::memory_order_relaxed) || !sink) return m;
    uint64_t cap = 0;
    m.ok = rd(reinterpret_cast<uintptr_t>(sink) + L.xp_list, &m.list) && m.list && rd(m.list + L.xplist_count, &m.count) &&
           rd(m.list + L.xplist_cap, &cap) && m.count <= cap;
    return m;
}
// The entries added since `m` (0 when unknown). With `drop` they are taken back out: *dropped = true.
uint32_t xp_since(const XpMark& m, bool drop, bool* dropped, bool* known = nullptr) {
    *dropped = false;
    if (known) *known = false;
    uintptr_t list = 0;
    uint64_t now = 0, cap = 0;
    if (!m.ok || !rd(reinterpret_cast<uintptr_t>(m.sink) + L.xp_list, &list) || list != m.list ||
        !rd(list + L.xplist_count, &now) || !rd(list + L.xplist_cap, &cap) || now > cap || now < m.count)
        return 0;
    const uint64_t added = now - m.count;
    if (drop && added) {
        if (!wr(list + L.xplist_count, m.count)) return 0;
        *dropped = true;
    }
    if (known) *known = true;
    return static_cast<uint32_t>(std::min<uint64_t>(added, 0xffffffffu));
}

struct GrantDone {
    bool ok = false;          // the apply and its requested XP suppression succeeded
    bool xp_known = false;    // the XP list was read before and after
    uint32_t experience = 0;  // XP entries the apply queued
    bool dropped = false;     // ... and they were taken back out
    const char* refusal = nullptr;  // XP suppression failed (not a fault of the game's apply)
};
// One grant through the game's per-operation apply (KnowledgeApplyOp: world twin, per-player apply, change list,
// version, analytics, XP), inside the game's knowledge update. no_xp: its XP entries are taken back out.
thread_local uint32_t t_own_grant = 0;  // the id Kiln's own grant is applying: the per-player apply's detour leaves it out
GrantDone grant_op(uintptr_t reg, void* sink, KilnEntity target, uint32_t id, uint8_t type, uint32_t value, bool no_xp) {
    alignas(8) uint8_t op[16] = {};
    std::memcpy(op, &id, 4);
    op[4] = type;
    const uint32_t v = type == KILN_KNOW_BOOL ? 1u : value;
    std::memcpy(op + 8, &v, 4);
    const uint32_t ctx = target ? g_context(target) : 0u;
    std::memcpy(op + 12, &ctx, 4);
    GrantDone d;
    const XpMark m = xp_mark(sink);
    if (no_xp && !m.ok) {
        xp_fault();
        d.refusal = "not applied: the pending XP list could not be validated; XP suppression is off";
        return d;
    }
    t_own_grant = id;
    const bool applied = g_apply_op(reinterpret_cast<void*>(reg), sink, op);
    t_own_grant = 0;
    if (!applied) return d;
    d.experience = xp_since(m, no_xp, &d.dropped, &d.xp_known);
    if (d.dropped) g_xp_dropped.fetch_add(d.experience, std::memory_order_relaxed);
    if (no_xp && !d.xp_known) {
        xp_fault();
        d.refusal = "the knowledge was applied, but its XP could not be safely removed (it may be paid); XP suppression is off";
        return d;
    }
    d.ok = true;
    return d;
}

// Applies one request inside the game's apply (detour). reg / sink: the apply's own arguments.
void apply_request(uintptr_t reg, void* sink, const Req& q, Done& d) {
    KilnKnowledgeResult& r = d.res;
    r.size = sizeof r;
    r.op = q.r.op;
    r.request = q.id;
    r.target = q.r.target;
    r.id = q.r.id;
    r.step = g_step.load();
    r.steps = static_cast<uint32_t>(r.step >= q.submitted ? r.step - q.submitted : 0);
    if (q.character_left()) {
        r.status = KILN_ERR_UNAVAILABLE;
        res_reason(r, "player %u left before the change", q.r.target);
        return;
    }
    MapView m = map_of(reg, q.r.target);
    if (!m.base) {
        r.status = KILN_ERR_UNAVAILABLE;
        res_reason(r, q.r.target ? "player %u is not in game (no knowledge loaded)" : "no world knowledge", q.r.target);
        return;
    }
    uint64_t before = 0;
    bool present = false;
    if (!map_state(m, q.r.id, &before, &present)) {
        r.status = KILN_ERR_INTERNAL;
        res_reason(r, "the knowledge map did not read");
        return;
    }
    r.before = static_cast<uint32_t>(before);
    if (q.r.op == KILN_KNOW_OP_GRANT) {
        const bool no_xp = (q.r.flags & KILN_KNOW_REQ_NO_EXPERIENCE) != 0;
        const GrantDone g = grant_op(reg, sink, q.r.target, q.r.id, q.type, q.r.value, no_xp);
        if (!g.ok) {
            r.status = g.refusal ? KILN_ERR_UNAVAILABLE : KILN_ERR_INTERNAL;
            res_reason(r, "%s", g.refusal ? g.refusal : "the game's knowledge apply faulted");
            if (!g.refusal) changes_fault();
            uint64_t after = before;
            map_state(m, q.r.id, &after, &present);
            r.after = static_cast<uint32_t>(after);
            r.changed = r.after != r.before;
            return;
        }
        r.experience = static_cast<uint8_t>(std::min<uint32_t>(g.experience, 255));
        r.experience_dropped = g.dropped ? 1 : 0;
    } else {
        const uint64_t ns = new_state(q.r.op, q.type, before, q.r.value);
        if (static_cast<uint32_t>(ns) != static_cast<uint32_t>(before)) {
            bool ok = true;
            if (present) {
                uintptr_t values = 0;
                const uint64_t i = g_index(reinterpret_cast<const void*>(m.base), q.r.id);
                ok = rd(m.base + L.block_values, &values) && values && wr(values + i * 8, ns);
            } else {
                ok = g_store(reinterpret_cast<void*>(m.base), q.r.id, ns);
            }
            uint16_t ver = 0;
            ok = ok && wr(m.dirty, m.dirty_value) && g_list_append(reinterpret_cast<void*>(m.changes), q.r.id, ns) &&
                 rd(m.version, &ver) && wr(m.version, static_cast<uint16_t>(ver + (ver == 0xffff ? 2 : 1)));
            if (!ok) {
                r.status = KILN_ERR_INTERNAL;
                res_reason(r, "the direct knowledge write faulted");
                return;
            }
        }
    }
    uint64_t after = 0;
    map_state(m, q.r.id, &after, &present);
    r.after = static_cast<uint32_t>(after);
    r.changed = r.after != r.before;
    r.status = KILN_OK;
    if (!r.changed)
        res_reason(r, q.r.op == KILN_KNOW_OP_GRANT ? "no change (already set: the game only raises values)"
                                                   : "no change (the value was already that)");
}

// ------------------------------------------------------------------------------------------- catch-ups --------
// The book (share_core.h): started from any thread, run inside the detour, finished in Post. g_cu_mu only (never held
// together with g_mu).
std::mutex g_cu_mu;
share::Book g_book;
struct GateNote {
    KilnOwner owner = 0;
    KilnEntity target = 0;
    uint32_t id = 0, value = 0, op = KILN_KNOW_OP_GRANT;
    bool ok = false;
    char why[96] = {};
};
std::vector<GateNote> g_cu_notes;                    // catch-up grants for the Gate, told in Post (g_cu_mu)
std::atomic<uint32_t> g_cu_notes_count{0};
std::atomic<uint32_t> g_cu_live{0};                  // live catch-ups (the detour's cheap check)
std::atomic<uint64_t> g_cu_rotate{0}, g_cu_grants{0};
// The character record of each block (scan_changes or observe_records_idle sees the game's mark of it; cleared when the block goes)
std::array<std::atomic<uint32_t>, 64> g_rec_gen{};
std::array<std::atomic<bool>, 64> g_rec_seen{};
std::array<std::atomic<uint64_t>, 64> g_rec_session{};   // whose record it was (session_of)
std::array<std::atomic<uint32_t>, 64> g_rec_mark_ver{};  // 0 = unmarked, else (block_version | 0x10000u)
std::array<std::atomic<uint32_t>, 64> g_idle_rec_ver{};  // last block_version inspected by observe_records_idle

// One step of every live catch-up, inside the game's apply after its queue and Kiln's requests. game_ops: the queue's
// operations this step; requests: Kiln's single requests applied before.
void run_catch_ups(uintptr_t reg, void* sink, uint32_t game_ops, uint32_t requests) {
    if (g_cu_live.load(std::memory_order_relaxed) == 0) return;
    std::lock_guard lock(g_cu_mu);
    const uint64_t step = g_step.load();
    const uint32_t limit = share::queue_limit(static_cast<uint32_t>(L.queue_cap));
    uint32_t grants = share::step_budget(limit, game_ops, requests), used = 0;
    uint32_t checks = share::kChecksPerStep;
    for (share::CatchUp* c : g_book.live(g_cu_rotate.fetch_add(1, std::memory_order_relaxed))) {
        if (c->final()) continue;
        const KilnEntity target = c->target;
        if (!map_of(reg, target).base) {
            g_book.left(target, step);
            continue;
        }
        if (!c->session) c->session = session_of(target);  // started before kiln.players had the player in game
        if (c->session && session_of(target) != c->session) {  // another character has the entity: nothing of this one to raise
            share::say(c->st, "player %u left", target);
            share::finish(*c, KILN_KNOW_CATCHUP_PLAYER_LEFT, step);
            continue;
        }
        uint8_t single = 0;
        if (!rd(reg + L.single, &single)) {
            share::say(c->st, "the player's knowledge block mode did not read");
            share::finish(*c, KILN_KNOW_CATCHUP_FAILED, step);
            continue;
        }
        // A single-player registry maps every valid entity to block 0 (as player_block does), not target - 1.
        const uint32_t i = single ? 0 : target - 1;
        if (i >= g_rec_seen.size()) {
            g_book.left(target, step);
            continue;
        }
        share::wake(*c, g_applying.load(), g_rec_seen[i].load(), g_rec_gen[i].load(), step);
        share::record_again(*c, g_rec_gen[i].load());
        if (c->st.state != KILN_KNOW_CATCHUP_RUNNING) continue;
        // this one's share: the step's budget, and its own lower limit counted against everything before it
        uint32_t mine = grants;
        if (c->queue_below) mine = std::min(mine, share::step_budget(c->queue_below, game_ops, requests + used));
        const uint32_t before = mine;
        const KilnOwner owner = c->owner;
        share::run(
            *c, mine, checks, step,
            [&](uint32_t id) {
                share::Look l;
                const uint8_t* o = player_object(id);
                l.type = object_type(o);
                l.expected = object_flags(o);
                const MapView m = map_of(reg, target);
                uint64_t st = 0;
                bool present = false;
                l.ok = m.base && map_state(m, id, &st, &present);
                l.current = static_cast<uint32_t>(st);
                return l;
            },
            [&](uint32_t id, uint8_t type, uint32_t value, bool no_xp) {
                share::Grant g;
                const MapView m = map_of(reg, target);
                uint64_t st = 0;
                bool present = false;
                if (!m.base) {
                    g.outcome = share::Outcome::Gone;
                    std::snprintf(g.why, sizeof g.why, "player %u left", target);
                    return g;
                }
                if (!map_state(m, id, &st, &present)) {
                    g.outcome = share::Outcome::Fault;
                    std::snprintf(g.why, sizeof g.why, "player %u's knowledge map did not read", target);
                    return g;
                }
                const uint32_t b = static_cast<uint32_t>(st);
                if ((type == KILN_KNOW_BOOL && b) || (type == KILN_KNOW_FLAGS && ((b >> (value & 31)) & 1))) {
                    g.outcome = share::Outcome::Already;
                    return g;
                }
                const GrantDone d = grant_op(reg, sink, target, id, type, value, no_xp);
                if (!d.ok) {
                    if (!d.refusal) changes_fault();
                    g.outcome = share::Outcome::Fault;
                    std::snprintf(g.why, sizeof g.why, "%s", d.refusal ? d.refusal : "the game's knowledge apply faulted");
                    return g;
                }
                uint64_t after = 0;
                map_state(m, id, &after, &present);
                const bool raised = static_cast<uint32_t>(after) != b;
                g.dropped = d.dropped ? d.experience : 0;
                if (!raised) {
                    g.outcome = share::Outcome::Failed;
                    std::snprintf(g.why, sizeof g.why, "the game's apply did not raise 0x%08x (value %u)", id, b);
                } else {
                    g_cu_grants.fetch_add(1, std::memory_order_relaxed);
                }
                if (owner && g_cu_notes.size() < 8192) {
                    GateNote n;
                    n.owner = owner, n.target = target, n.id = id, n.value = value, n.ok = raised;
                    std::snprintf(n.why, sizeof n.why, "%s", g.why);
                    g_cu_notes.push_back(n);
                    g_cu_notes_count.store(static_cast<uint32_t>(g_cu_notes.size()), std::memory_order_release);
                }
                return g;
            },
            [&](uint32_t id, uint32_t value) {
                if (!g_tell_game.load(std::memory_order_relaxed)) return;
                GateNote n;  // never left out: a step's checks bound them
                n.target = target, n.id = id, n.value = value, n.op = KILN_PLAYERS_GATE_KNOW_AT_LEAST, n.ok = true;
                g_cu_notes.push_back(n);
                g_cu_notes_count.store(static_cast<uint32_t>(g_cu_notes.size()), std::memory_order_release);
            });
        const uint32_t spent = before - mine;
        used += spent;
        grants -= std::min(grants, spent);
    }
    if (!g_changes_ok.load()) g_book.stop_all(step, "the game's knowledge apply faulted: the in-step apply is off");
}

const KilnPlayersGateInternalApi* players_gate();
void report_share_rows();  // the native rows of shared progression (with the table)

// Post: catch-ups whose player left end, final ones are logged and retired, the Gate is told the grants.
void catch_up_post(uintptr_t reg, uint64_t step) {
    if (g_cu_live.load(std::memory_order_acquire) == 0 && g_cu_notes_count.load(std::memory_order_acquire) == 0) return;
    std::vector<GateNote> notes;
    std::vector<KilnKnowledgeCatchUpStatus> ended;
    {
        std::lock_guard lock(g_cu_mu);
        notes.swap(g_cu_notes);
        g_cu_notes_count.store(0, std::memory_order_release);
        if (g_cu_live.load(std::memory_order_relaxed) == 0 && notes.empty()) return;
        for (share::CatchUp* c : g_book.live())
            if (!c->final() && !player_block(reg, c->target)) g_book.left(c->target, step);
        g_book.retire(&ended);
        g_cu_live = g_book.live_count();
    }
    static const char* const kState[] = {"waiting", "running", "done", "cancelled", "player left", "failed"};
    for (const auto& st : ended)
        KI("catch-up %llu for player %u: %s after %u steps: %u of %u ids reached (%u raised, %u skipped), %u grants applied, "
           "%u failed, %u XP entries taken out%s%s",
           static_cast<unsigned long long>(st.id), st.target, st.state < 6 ? kState[st.state] : "?", st.steps, st.reached,
           st.entries, st.raised, st.skipped, st.applied, st.failed, st.experience_dropped, st.reason[0] ? ": " : "", st.reason);
    if (const auto* pg = players_gate())
        for (const GateNote& n : notes)
            pg->knowledge_done(n.owner, n.target, n.id, n.value, n.op, n.ok ? 1u : 0u, KilnStr{n.why, std::strlen(n.why)});
}

// ------------------------------------------------------------------------------------------- experience guard -
// experience_guard: per player, the ids whose knowledge XP is withheld (every owner's together). The detour on the
// per-player apply (quests/KnowledgeApplyPlayer: (registry, xp context, op, player 1..16), from KnowledgeApplyOp's player
// loop) is installed at the first non-empty set, so a server that never uses the guard has no hook there (Enshrouded
// Together's own reward guard detours the same function).
std::mutex g_guard_mu;
std::map<std::pair<KilnOwner, KilnEntity>, std::vector<uint32_t>> g_guard_sets;  // (owner, player) -> ids (g_guard_mu)
std::array<std::unordered_set<uint32_t>, 64> g_guard_ids;          // per block: the union (g_guard_mu)
std::atomic<uint64_t> g_guard_players{0};                          // bit i: block i has ids (the detour's fast check)
std::atomic<uint32_t> g_guard_count{0};
std::atomic<int> g_guard_hook_state{0};  // 0 not installed, 1 installed, -1 the install failed

// The guard withholds only while every part it needs works: ShareStatus.guard's test (owner liveness aside: without it
// no id is ever admitted). Each part only ever turns off, at load or by a fault (xp_fault, changes_fault, the detour's
// install), so once this is false the guard stays off: every withholding path (the per-player detour's cut, the quest
// reward's empty list) asks it at the moment it would withhold, and guard_off drops the ids so none outlive the fault.
bool guard_live() {
    return g_know_ok.load(std::memory_order_relaxed) && g_changes_ok.load(std::memory_order_relaxed) &&
           g_xp_ok.load(std::memory_order_relaxed) && g_apply_player_ok &&
           g_guard_hook_state.load(std::memory_order_relaxed) >= 0;
}

// The guard went off: every owner's ids for every player go, so nothing is withheld any more and ShareStatus counts none.
// The flag that turned it off is stored before this takes g_guard_mu, and t_experience_guard asks guard_live() again
// under that lock before it stores ids, so a set racing the fault is either dropped here or refused there.
void guard_off(const char* why) {
    size_t sets = 0;
    {
        std::lock_guard lock(g_guard_mu);
        sets = g_guard_sets.size();
        if (!sets) return;
        g_guard_sets.clear();
        for (auto& u : g_guard_ids) u.clear();
        g_guard_players.store(0, std::memory_order_release);
        g_guard_count = 0;
    }
    KW("experience guard off (%s): %zu id lists dropped, no XP is withheld any more", why, sets);
}

// What the guard withheld (0.2.0-dev.32.17, kindred-api): the hooks note each withholding here (the per-player apply and
// the quest reward helper run inside the game's update, on its threads), and the step's Post posts them as
// KILN_KNOW_EVENT_XP_WITHHELD (post_withheld). g_withheld_mu is a leaf: nothing is taken while it is held, whatever the
// hook's caller holds (a catch-up's grant runs the per-player apply too); Post takes it alone, then g_mu.
struct Withheld {
    KilnEntity player = 0;
    uint32_t id = 0;
    uint32_t flags = 0;    // KILN_KNOW_WITHHELD_*
    uint32_t amount = 0;   // QUEST_REWARD: the amount
    uint32_t source = 0;   // QUEST_REWARD: the game's ExperienceSourceType
    uint64_t entries = 0;  // the XP entries taken out (QUEST_REWARD: 1)
};
constexpr size_t kWithheldMax = 4096;  // notes a step keeps (the event ring's size); more are counted and logged, not posted
std::mutex g_withheld_mu;
std::vector<Withheld> g_withheld;                 // g_withheld_mu
std::map<std::pair<KilnEntity, uint32_t>, size_t> g_withheld_ids;  // knowledge notes by (player, id), g_withheld_mu
std::atomic<uint32_t> g_withheld_pending{0};
std::atomic<uint64_t> g_withheld_lost{0};
std::atomic<uint64_t> g_withheld_lost_seen{0};
void note_withheld(const Withheld& w) {
    std::lock_guard lock(g_withheld_mu);
    const auto key = std::make_pair(w.player, w.id);
    if (w.flags == KILN_KNOW_WITHHELD_KNOWLEDGE) {
        if (const auto it = g_withheld_ids.find(key); it != g_withheld_ids.end()) {
            g_withheld[it->second].entries += w.entries;
            return;  // a Counter or Flags id can pay more than once in a step: one event, all its cut entries
        }
    }
    if (g_withheld.size() >= kWithheldMax) {
        g_withheld_lost.fetch_add(1, std::memory_order_release);
        return;
    }
    if (w.flags == KILN_KNOW_WITHHELD_KNOWLEDGE) g_withheld_ids.emplace(key, g_withheld.size());
    g_withheld.push_back(w);
    g_withheld_pending.store(static_cast<uint32_t>(g_withheld.size()), std::memory_order_release);
}

// Whether the guard withholds id's XP for player p now (a live guard and one of the player's ids).
bool guarded(KilnEntity p, uint32_t id) {
    if (p == 0 || p > 64 || !((g_guard_players.load(std::memory_order_acquire) >> (p - 1)) & 1) || !guard_live())
        return false;
    std::lock_guard lock(g_guard_mu);
    return g_guard_ids[p - 1].contains(id);
}

struct ApplyPlayerFrame {
    void* op16 = nullptr;
    void* xp_list = nullptr;
    uint64_t player_arg = 0;
    uint32_t player = 0;
    uint32_t id = 0;
    XpMark mark{};
};
struct ApplyPlayerStack {
    static constexpr size_t kCap = 16;
    ApplyPlayerFrame frames[kCap];
    size_t depth = 0;
};
thread_local ApplyPlayerStack t_apply_player;

void on_apply_player_before(gf::quests::knowledgeApplyPlayer::BeforeEvent& ev) {
    const uint32_t p = static_cast<uint32_t>(ev.player);
    const uint64_t mask = g_guard_players.load(std::memory_order_acquire);
    if (p == 0 || p > 64 || !((mask >> (p - 1)) & 1)) return;
    uint32_t id = 0;
    if (!ev.op16 || !rd(reinterpret_cast<uintptr_t>(ev.op16), &id) || !guarded(p, id)) return;
    if (t_apply_player.depth >= ApplyPlayerStack::kCap) return;
    ApplyPlayerFrame& f = t_apply_player.frames[t_apply_player.depth++];
    f.op16 = ev.op16;
    f.xp_list = ev.xpList;
    f.player_arg = ev.player;
    f.player = p;
    f.id = id;
    f.mark = xp_mark(ev.xpList);
}

// The game's own grant of a player knowledge entry (a quest, a pickup, a trigger): the character's, whatever a mod's list
// gave before. The game calls the per-player apply only for the players an operation is for
void note_game_grant(uint32_t player, const void* op16) {
    uint32_t op[4] = {};
    if (!op16 || !copy_guarded(op, op16, sizeof op) || !op[0] || op[0] == t_own_grant || !player_object(op[0])) return;
    Done d;
    d.game = true;
    d.res.op = KILN_KNOW_OP_GRANT, d.res.target = player, d.res.id = op[0], d.res.status = KILN_OK;
    d.value = op[2];
    std::lock_guard lock(g_mu);
    g_done.push_back(d);
    g_done_count.store(static_cast<uint32_t>(g_done.size()), std::memory_order_release);
}

void on_apply_player_after(gf::quests::knowledgeApplyPlayer::AfterEvent& ev) {
    if (g_tell_game.load(std::memory_order_acquire) && !ev.cancelled()) note_game_grant(static_cast<uint32_t>(ev.player), ev.op16);
    if (t_apply_player.depth == 0) return;
    const ApplyPlayerFrame& top = t_apply_player.frames[t_apply_player.depth - 1];
    if (top.op16 != ev.op16 || top.xp_list != ev.xpList || top.player_arg != ev.player) return;
    const ApplyPlayerFrame f = top;
    --t_apply_player.depth;
    if (!ev.cancelled() && guard_live()) {  // off since (a fault on another thread): the XP is paid
        bool dropped = false, known = false;
        const uint32_t n = xp_since(f.mark, true, &dropped, &known);
        if (dropped) {
            g_xp_withheld.fetch_add(n, std::memory_order_relaxed);
            Withheld w;
            w.player = f.player, w.id = f.id, w.flags = KILN_KNOW_WITHHELD_KNOWLEDGE, w.entries = n;
            note_withheld(w);
        }
        if (!known) xp_fault();  // natural play still runs; never guess a count or leave the guard advertised as working
    }
}

void guard_publish_locked(uint32_t block) {
    uint64_t mask = g_guard_players.load();
    mask = g_guard_ids[block].empty() ? mask & ~(1ull << block) : mask | (1ull << block);
    g_guard_players.store(mask, std::memory_order_release);
    uint32_t total = 0;
    for (const auto& x : g_guard_ids) total += static_cast<uint32_t>(x.size());
    g_guard_count = total;
}

void guard_rebuild_locked(uint32_t block) {
    auto& u = g_guard_ids[block];
    u.clear();
    for (const auto& [key, ids] : g_guard_sets)
        if (key.second == block + 1) u.insert(ids.begin(), ids.end());
    guard_publish_locked(block);
}

// A player left (0: every player, the world stopped): their ids go.
void guard_player_left(KilnEntity player) {
    if (g_guard_count.load(std::memory_order_acquire) == 0) return;
    std::lock_guard lock(g_guard_mu);
    if (g_guard_sets.empty()) return;
    bool any = false;
    for (auto it = g_guard_sets.begin(); it != g_guard_sets.end();) {
        if (player == 0 || it->first.second == player) {
            it = g_guard_sets.erase(it);
            any = true;
        } else {
            ++it;
        }
    }
    if (!any) return;
    for (uint32_t b = 0; b < 64; ++b)
        if (player == 0 || b + 1 == player) guard_rebuild_locked(b);
}

// ------------------------------------------------------------------------------------------- quest rewards ----
// quests.quest_rewards (0.2.0-dev.32.13, kf-quest-xp): trigger_quest_rewards pays a finished quest's XP outside the
// per-player apply, through one helper (quests/QuestReward: (out, program ctx, &player, &rewards, knowledge id = the
// quest's entry id)). The helper resolves the rewards' amounts into a short local list, pushes the "rewarded" mark and,
// only when the push succeeded, pays the list and announces each amount (XPGainedEvent). The detour notes the call (player,
// entry id, guarded or not) for the mid hook at quests/QuestRewardPaid, right after the push succeeded (rax = the list's
// length, rsi = its start): it reads the amounts and, for a guarded id, sets the length to 0, so the mark is set and
// nothing is paid or announced. kiln.progression is told either way (the entry id for the game's announcements, or the
// withheld amounts as its own events). Installed at load: the helper runs once per finished quest.
struct QuestCall {
    bool active = false, withhold = false, seen = false, bad = false, withheld = false;
    void* out_arg = nullptr;
    void* player_ptr = nullptr;
    KilnEntity player = 0;
    uint32_t entry = 0, count = 0;
    uint32_t amounts[KILN_PROGRESSION_QUEST_AMOUNTS] = {};
    uint8_t sources[KILN_PROGRESSION_QUEST_AMOUNTS] = {};
};
thread_local QuestCall t_quest;  // the helper runs on the program's job thread; before/after and tap share it
std::atomic<int> g_quest_state{0};  // 0 not resolved on this build, 1 hooks in, -1 an install failed or a read faulted
std::atomic<uint64_t> g_quest_withheld{0};  // XP the guard kept from quest rewards since the start

// The quest part turning off ends only quest-reward withholding (the detour passes through); the guard's ids stay for the
// knowledge XP the per-player apply still withholds (quests.experience_guard stays on, quest_reward_guard goes off).
void quest_fault(const char* what) {
    if (g_quest_state.exchange(-1) != -1) set_reason("quest rewards: %s: quest-reward XP is not withheld any more", what);
}

void on_quest_reward_paid(gf::quests::questReward::tap_rewardPaid::ModifyEvent& ev) {
    QuestCall& t = t_quest;
    if (!t.active || t.seen) return;
    t.seen = true;
    const uint64_t n = ev.rewardCount;
    if (n > KILN_PROGRESSION_QUEST_AMOUNTS) {
        t.bad = true;  // never guess: the game pays as it would
        return;
    }
    const uintptr_t base = reinterpret_cast<uintptr_t>(ev.rewardList);
    for (uint64_t i = 0; i < n; ++i) {
        const uintptr_t e = base + static_cast<uintptr_t>(i * L.quest_stride);
        // the entry's first byte is its source (sigdb: the payment loop's event fill reads it without a displacement)
        if (!rd(e + L.quest_amount, &t.amounts[i]) || !rd(e, &t.sources[i])) {
            t.bad = true;
            return;
        }
    }
    t.count = static_cast<uint32_t>(n);
    if (t.withhold && n && guard_live()) {  // the guard may have gone off since the call began: then the game pays
        ev.rewardCount = 0;  // an empty list: the mark stays pushed, nothing is paid or announced
        t.withheld = true;
    }
}

void on_quest_reward_before(gf::quests::questReward::BeforeEvent& ev) {
    // not re-entered by the game; once a fault turned the part off (or it never went on) the call passes through: no
    // list is read and kiln.progression is told nothing, so QuestEntryId stays 0 while quests.quest_rewards is off
    if (t_quest.active || g_quest_state.load(std::memory_order_relaxed) <= 0) return;
    QuestCall& t = t_quest;
    t = QuestCall{};
    t.out_arg = ev.out;
    t.player_ptr = ev.playerPtr;
    uint32_t p = 0;
    if (ev.playerPtr) rd(reinterpret_cast<uintptr_t>(ev.playerPtr), &p);
    t.player = p;
    t.entry = ev.knowledgeId;
    t.withhold = guarded(p, ev.knowledgeId);
    t.active = true;
}

void on_quest_reward_after(gf::quests::questReward::AfterEvent& ev) {
    QuestCall& t = t_quest;
    if (!t.active || t.out_arg != ev.out || t.player_ptr != ev.playerPtr || t.entry != ev.knowledgeId) return;
    t.active = false;
    if (ev.cancelled()) return;
    if (t.bad) {
        quest_fault("the reward list did not read");
        return;
    }
    if (!t.seen || !t.count) return;  // the mark was not pushed (the game pays nothing then), or no XP rewards
    uint64_t sum = 0;
    for (uint32_t i = 0; i < t.count; ++i) sum += t.amounts[i];
    if (t.withheld) {
        g_quest_withheld.fetch_add(sum, std::memory_order_relaxed);
        KI("experience guard: quest 0x%08x's reward of %llu XP withheld for player %u", t.entry,
           static_cast<unsigned long long>(sum), t.player);
        for (uint32_t i = 0; i < t.count; ++i) {
            Withheld w;
            w.player = t.player, w.id = t.entry, w.flags = KILN_KNOW_WITHHELD_QUEST_REWARD, w.amount = t.amounts[i];
            w.source = t.sources[i], w.entries = 1;
            note_withheld(w);
        }
    }
    kiln::progression::quest_reward(g_api, t.player, t.entry, t.amounts, t.sources, t.count, t.withheld);
}

bool quest_on() { return g_quest_state.load() > 0; }

// Shared-progression state belongs to the calling owner, not to kiln-quests.dll's hook owner. Subscribe before
// admission, then check liveness under the same lock the retiring callback takes (a racing late call cannot revive it).
const KilnOwnersInternalApi* g_share_owners = nullptr;
void KILN_CALL share_owner_retiring(KilnOwner owner, void*) {
    local_journal_owner_gone(owner);  // its joined-client journal watches (0.2.0-dev.33.17)
    // A fault removes this observer for every subsequent owner, including journal watches.
    // Finish the shared cleanup without allocating even when the process is out of memory.
    {
        std::lock_guard lock(g_cu_mu);
        g_book.cancel_owner(owner, g_step.load());
        std::erase_if(g_cu_notes, [&](const GateNote& n) { return n.owner == owner; });
        g_cu_notes_count.store(static_cast<uint32_t>(g_cu_notes.size()), std::memory_order_release);
        // Keep g_cu_live until Post retires the final statuses, including when this cancelled the last live one.
    }
    {
        std::lock_guard lock(g_guard_mu);
        auto it = g_guard_sets.lower_bound({owner, 0});
        while (it != g_guard_sets.end() && it->first.first == owner) {
            const auto player = it->first.second;
            // Only shrink the union. Use the departing owner's list as scratch and keep
            // any id another owner still guards for this player (experience_guard_set sorts each list).
            auto& removed = it->second;
            for (const auto& [key, ids] : g_guard_sets) {
                if (key.first == owner || key.second != player) continue;
                std::erase_if(removed, [&](uint32_t id) { return std::binary_search(ids.begin(), ids.end(), id); });
                if (removed.empty()) break;
            }
            for (uint32_t id : removed) g_guard_ids[player - 1].erase(id);
            it = g_guard_sets.erase(it);
            guard_publish_locked(player - 1);
        }
    }
}

bool share_owner_ready() {
    static std::once_flag once;
    static bool ready = false;
    std::call_once(once, [] {
        g_share_owners = static_cast<const KilnOwnersInternalApi*>(g_api->service(kstr(KILN_OWNERS_INTERNAL_SERVICE), 1));
        if (!g_share_owners || g_share_owners->header.size < offsetof(KilnOwnersInternalApi, grants) + sizeof(void*) ||
            !g_share_owners->grants) return;
        const auto* hooks = kiln::hooks_v2(g_api);
        KilnHandle observer = 0;
        if (!hooks || hooks->header.size < offsetof(KilnHooksApi, subscribe_owner_retiring) + sizeof(void*) ||
            !hooks->subscribe_owner_retiring ||
            hooks->subscribe_owner_retiring(g_owner, &share_owner_retiring, nullptr, &observer) != KILN_OK) return;
        ready = true;
    });
    return ready;
}

KilnResult share_owner_check(KilnOwner owner) {
    if (!share_owner_ready()) return KILN_ERR_UNAVAILABLE;
    if (!owner) return KILN_OK;
    uint32_t grants = 0;
    return g_share_owners->grants(owner, &grants);
}

struct ApplyQueueFrame {
    void* registry = nullptr;
    void* queue = nullptr;
    void* sink = nullptr;
    bool ours = false;
    uint32_t n = 0;
};
struct ApplyQueueStack {
    static constexpr size_t kCap = 8;
    ApplyQueueFrame frames[kCap];
    size_t depth = 0;
};
thread_local ApplyQueueStack t_apply_queue;

void on_apply_queue_before(gf::quests::knowledgeApplyQueue::BeforeEvent& ev) {
    uint32_t n = 0;
    if (ev.queue && rd(reinterpret_cast<uintptr_t>(ev.queue) + L.queue_count, &n)) {
        uint32_t m = g_queue_max.load();
        while (n > m && !g_queue_max.compare_exchange_weak(m, n)) {
        }
    }
    const bool ours = g_changes_ok.load(std::memory_order_relaxed) &&
                      reinterpret_cast<uintptr_t>(ev.registry) == g_reg_any.load();
    if (ours && !g_applying.exchange(true)) baseline_world(reinterpret_cast<uintptr_t>(ev.registry));
    if (t_apply_queue.depth < ApplyQueueStack::kCap)
        t_apply_queue.frames[t_apply_queue.depth++] = ApplyQueueFrame{ev.registry, ev.queue, ev.sink, ours, n};
}

// Record character-record markers (e[12] == 2) inside knowledgeApplyQueue so idle mode, guard-only mode, and
// same-step join+record arrivals all set g_rec_seen[i] without waking WaitWorldJobs on every tick.
// Skips unchanged block versions via g_idle_rec_ver[i] and deduplicates with scan_changes() via g_rec_mark_ver[i].
void observe_records_idle(uintptr_t reg) {
    uint8_t single = 0;
    uintptr_t blocks = 0;
    uint64_t nblocks = 0;
    if (!rd(reg + L.single, &single) || !rd(reg + L.blocks, &blocks) ||
        !rd(reg + L.blocks + 8, &nblocks) || nblocks > 64)
        return;
    const uint32_t nb = single ? 1u : static_cast<uint32_t>(nblocks);
    for (uint32_t i = 0; i < nb; ++i) {
        const uintptr_t b =
            (blocks && i < nblocks) ? blocks + static_cast<uintptr_t>(i) * static_cast<uintptr_t>(L.stride) : 0;
        uint8_t valid = 0;
        if (!b || !rd(b + L.block_valid, &valid) || valid == 0) {
            g_idle_rec_ver[i].store(0, std::memory_order_relaxed);
            g_rec_seen[i].store(false, std::memory_order_release);
            g_rec_mark_ver[i].store(0, std::memory_order_relaxed);
            continue;
        }
        uint16_t ver = 0;
        if (!rd(b + L.block_version, &ver)) continue;
        const uint32_t tag = static_cast<uint32_t>(ver) | 0x10000u;
        if (g_idle_rec_ver[i].load(std::memory_order_relaxed) == tag) continue;
        g_idle_rec_ver[i].store(tag, std::memory_order_relaxed);
        uintptr_t data = 0;
        uint64_t count = 0;
        if (!rd(b + L.block_changes, &data) || !rd(b + L.block_changes + L.list_count, &count) || !data ||
            count == 0 || count > 100000)
            continue;
        for (uint64_t j = 0; j < count; ++j) {
            uint8_t e[16] = {};
            if (!copy_guarded(e, reinterpret_cast<const void*>(data + j * static_cast<uintptr_t>(L.list_entry)), 16))
                break;
            if (e[12] == 2) {
                if (g_rec_mark_ver[i].exchange(tag, std::memory_order_acq_rel) != tag) {
                    g_rec_gen[i].fetch_add(1, std::memory_order_relaxed);
                    g_rec_session[i].store(session_of(i + 1), std::memory_order_relaxed);
                    g_rec_seen[i].store(true, std::memory_order_release);
                }
                break;
            }
        }
    }
}

void on_apply_queue_after(gf::quests::knowledgeApplyQueue::AfterEvent& ev) {
    if (t_apply_queue.depth == 0) return;
    const ApplyQueueFrame& top = t_apply_queue.frames[t_apply_queue.depth - 1];
    if (top.registry != ev.registry || top.queue != ev.queue || top.sink != ev.sink) return;
    const ApplyQueueFrame f = top;
    --t_apply_queue.depth;
    if (ev.cancelled() || !f.ours) return;
    g_detour_runs.fetch_add(1);
    g_last_detour_step = g_step.load();
    struct InFlightGuard {
        bool active = false;
        ~InFlightGuard() {
            if (active) g_apply_in_flight.fetch_sub(1, std::memory_order_release);
        }
    } in_flight;
    std::deque<Req> todo;
    if (g_pending_count.load(std::memory_order_acquire) != 0) {
        g_apply_in_flight.fetch_add(1, std::memory_order_acq_rel);
        in_flight.active = true;
        std::lock_guard lock(g_mu);
        todo.swap(g_pending);
        g_pending_count.store(0, std::memory_order_release);
    }
    if (!todo.empty()) {
        std::vector<Done> done;
        done.reserve(todo.size());
        for (const Req& q : todo) {
            Done d;
            d.cb = q.r.callback;
            d.owner = q.owner, d.value = q.r.value, d.session = q.session;
            d.user = q.r.user;
            apply_request(reinterpret_cast<uintptr_t>(ev.registry), ev.sink, q, d);
            done.push_back(d);
        }
        std::lock_guard lock(g_mu);
        for (Done& d : done) {
            if (d.res.status == KILN_OK && d.res.changed)
                g_sources[(static_cast<uint64_t>(d.res.target) << 32) | d.res.id] = d.res.request;
            g_done.push_back(d);
        }
        g_sources_count.store(static_cast<uint32_t>(g_sources.size()), std::memory_order_release);
        g_done_count.store(static_cast<uint32_t>(g_done.size()), std::memory_order_release);
    }
    // the catch-ups' grants of this step, after the game's queue (n operations) and Kiln's single requests
    if (g_changes_ok.load(std::memory_order_relaxed)) {
        run_catch_ups(reinterpret_cast<uintptr_t>(ev.registry), ev.sink, f.n, static_cast<uint32_t>(todo.size()));
        observe_records_idle(reinterpret_cast<uintptr_t>(ev.registry));
    }
}

// ------------------------------------------------------------------------------------------- shadows / changes --
struct Shadow {
    bool valid = false;
    uint16_t version = 0;
    std::unordered_map<uint32_t, uint32_t> v;
};
Shadow g_world_sh;
std::array<Shadow, 64> g_block_sh;

bool fill_shadow(uintptr_t base, uintptr_t version_at, Shadow& sh) {
    sh.v.clear();
    bool ok = map_each(base, [&](uint32_t id, uint64_t st) {
        if (static_cast<uint32_t>(st)) sh.v[id] = static_cast<uint32_t>(st);
    });
    rd(version_at, &sh.version);
    sh.valid = ok;
    return ok;
}

// The world's first knowledge update: the save's knowledge is in the map now. Its load is not a change (a lab run
// without this reported all 566 entries of the save as gained), so this is where the change events start from.
void baseline_world(uintptr_t reg) {
    uint32_t cnt = 0;
    rd(reg + L.world_map + L.block_count, &cnt);
    if (g_events_observed.load(std::memory_order_acquire)) {
        std::lock_guard lock(g_mu);
        fill_shadow(reg + L.world_map, reg + L.world_version, g_world_sh);
    }
    KI("first knowledge update of this world at step %llu: world map %u entries (the save's knowledge, the change "
       "events' baseline)", static_cast<unsigned long long>(g_step.load()), cnt);
}

// The change list of one map this step -> events (g_mu held by the caller for emit)
void scan_changes(uintptr_t base, uintptr_t list, uintptr_t version_at, KilnEntity target, Shadow& sh, bool world) {
    uint16_t ver = 0;
    if (!rd(version_at, &ver)) return;
    if (!sh.valid) {
        fill_shadow(base, version_at, sh);
        return;
    }
    if (ver == sh.version) return;
    sh.version = ver;
    uintptr_t data = 0;
    uint64_t count = 0;
    bool full = !rd(list, &data) || !rd(list + L.list_count, &count) || count > 100000 || (count && !data);
    std::vector<std::pair<uint32_t, uint32_t>> seen;
    for (uint64_t i = 0; !full && i < count; ++i) {
        uint8_t e[16] = {};
        if (!copy_guarded(e, reinterpret_cast<const void*>(data + i * static_cast<uintptr_t>(L.list_entry)), 16)) {
            full = true;
            break;
        }
        uint32_t id = 0, value = 0;
        std::memcpy(&id, e, 4);
        std::memcpy(&value, e + 4, 4);
        if (e[12] == 2 && !world) {
            // The game's mark of a character's record: nothing else writes it. The load (0x9a1110) put the record straight
            // into the map and raised a flag; the game's knowledge update (0x9a48e0, in this step) took the flag down,
            // cleared this list and left this one entry (the whole map goes to the client). So the record is the map now,
            // and it is no change. (A flag can't show this from Post: it is down again by then. A grant applied later in the
            // same step, after the entry, is inside the record too; a player that hasn't arrived gets none.)
            fill_shadow(base, version_at, sh);
            if (target >= 1 && target <= g_rec_gen.size()) {  // catch-ups wait for it (share_core.h wake / record_again)
                const uint32_t tag = static_cast<uint32_t>(ver) | 0x10000u;
                if (g_rec_mark_ver[target - 1].exchange(tag, std::memory_order_acq_rel) != tag) {
                    g_rec_gen[target - 1].fetch_add(1);
                    g_rec_session[target - 1].store(session_of(target), std::memory_order_relaxed);
                    g_rec_seen[target - 1] = true;
                }
            }
            KI("player %u: knowledge map %zu set entries from the character's record (the change events' baseline)", target, sh.v.size());
            return;
        }
        if (e[12] != 0) {  // a clear / resend marker: rescan the whole map
            full = true;
            break;
        }
        if (id) seen.emplace_back(id, value);
    }
    if (full || (count == 0 && seen.empty())) {
        // version changed without a readable list: diff the whole map
        std::unordered_map<uint32_t, uint32_t> now;
        if (!map_each(base, [&](uint32_t id, uint64_t st) {
                if (static_cast<uint32_t>(st)) now[id] = static_cast<uint32_t>(st);
            }))
            return;
        seen.clear();
        for (auto& [id, v] : now)
            if (auto it = sh.v.find(id); it == sh.v.end() || it->second != v) seen.emplace_back(id, v);
        for (auto& [id, v] : sh.v)
            if (!now.contains(id)) seen.emplace_back(id, 0u);
    }
    for (auto& [id, value] : seen) {
        auto it = sh.v.find(id);
        const uint32_t old = it == sh.v.end() ? 0u : it->second;
        if (old == value) continue;
        if (value) sh.v[id] = value;
        else if (it != sh.v.end()) sh.v.erase(it);
        KilnKnowledgeEvent ev{};
        ev.kind = KILN_KNOW_EVENT_CHANGED;
        ev.target = target;
        ev.id = id;
        ev.old_value = old;
        ev.new_value = value;
        if (auto s = g_sources.find((static_cast<uint64_t>(target) << 32) | id); s != g_sources.end()) ev.request = s->second;
        ev.extra = world ? object_type(world_object(id)) : object_type(player_object(id));
        emit(ev);
        c_changes.fetch_add(1);
    }
}

// ------------------------------------------------------------------------------------------- holds / security --
struct Held {
    uint64_t id = 0;
    uint32_t kind = 0;  // KILN_KNOW_LISTEN_CLIENT / _DIALOGUE
    KilnEntity player = 0, npc = 0;
    uint32_t line = 0;
    KilnKnowledgeQuery requirement{};
    std::vector<KilnKnowledgeOp> ops;
    uint64_t held_step = 0;
    bool announced = false;
    uint32_t checks = 0;
    float distance = -1.f;
    int32_t decision = KILN_KNOW_DEFAULT;  // ALLOW / DENY from decide(), DEFAULT: the default rule
    bool due = false;                      // decide() was called: resolve at the next pass
};
std::deque<Held> g_held;  // g_mu
std::atomic<uint32_t> g_held_count{0};
std::atomic<uint64_t> g_next_held{1};
std::atomic<uint32_t> g_listen{0};

struct Settings {
    bool veto_client = false, check_dialogue = false, log_client = true;
    float dialogue_range = 12.f;
};
Settings g_set;                        // g_mu
std::unordered_set<uint32_t> g_allow;  // g_mu: file list + runtime list
std::vector<uint32_t> g_allow_runtime;
std::vector<std::string> g_allow_names;  // names from the file, resolved when the catalog exists
std::atomic<bool> g_veto{false}, g_check{false};
std::unordered_set<uint64_t> g_logged_client;  // (player << 32 | id) logged once (g_mu)
std::filesystem::file_time_type g_cfg_time{};
std::filesystem::path g_cfg_path;

void update_flags_locked() {
    g_veto = g_set.veto_client;
    g_check = g_set.check_dialogue;
}

// handle_knowledge_trigger_input, just before the game's KnowledgeQueuePush: knowledgeOp (rdx) = the operation
// (16 bytes). A vetoed operation keeps its slot with id 0 (the game drops unknown ids), so the input still counts as
// consumed (declared mutatesMemory: true on the tap).
void on_input_push(const gf::quests::knowledgeInputPush::tap_inputPush::Event& ev) {
    uint8_t op[16] = {};
    if (!copy_guarded(op, ev.knowledgeOp, 16)) return;
    KilnKnowledgeOp o{};
    std::memcpy(&o.id, op, 4);
    o.type = op[4];
    std::memcpy(&o.value, op + 8, 4);
    std::memcpy(&o.context, op + 12, 4);
    if (!o.id) return;
    c_client.fetch_add(1);
    const KilnEntity player = (o.context & 0xff) == 1 ? (o.context >> 16) : 0;
    bool veto = false;
    uint64_t held = 0;
    {
        std::lock_guard lock(g_mu);
        if (g_veto.load() && !g_allow.contains(o.id)) {
            veto = true;
            held = g_next_held.fetch_add(1);
            Held h;
            h.id = held;
            h.kind = KILN_KNOW_LISTEN_CLIENT;
            h.player = player;
            h.ops.push_back(o);
            h.held_step = g_step.load();
            g_held.push_back(std::move(h));
            g_held_count.store(static_cast<uint32_t>(g_held.size()), std::memory_order_release);
        }
        KilnKnowledgeEvent ev_out{};
        ev_out.kind = KILN_KNOW_EVENT_CLIENT;
        ev_out.target = player;
        ev_out.id = o.id;
        ev_out.old_value = o.type;
        ev_out.new_value = o.value;
        ev_out.request = held;
        ev_out.flags = veto ? 1u : 0u;
        emit(ev_out);
        if (g_set.log_client && g_logged_client.insert((static_cast<uint64_t>(player) << 32) | o.id).second)
            KI("client knowledge from player %u: 0x%08x type %u value %u (%s; first time this session)", player, o.id,
               o.type, o.value, veto ? "held by the veto" : "passed");
    }
    if (veto) {
        const uint32_t zero = 0;
        if (!copy_guarded(ev.knowledgeOp, &zero, 4)) KW("could not neutralise a client operation");
        c_vetoed.fetch_add(1);
    }
}

// unlock_knowledge_from_dialog_option_input, right after FindDialogLine: dialogOption (rax) = the line
// (NpcDialogOptionResourceBase), selectAction (rsi) = the player's SelectDialogOptionAction {line id, target NPC,
// version}, programCtx (r14) = the program context. Holding clears dialogOption: the game then pushes nothing for this
// input and still marks it consumed.
void on_dialog_line(gf::quests::dialogLineFound::tap_lineFound::ModifyEvent& ev) {
    if (!ev.dialogOption || !(g_check.load(std::memory_order_relaxed) || (g_listen.load(std::memory_order_relaxed) & KILN_KNOW_LISTEN_DIALOGUE)))
        return;
    // the line's requirement and operations with the build's layout (by name): off, the game keeps the line (no hold)
    const qb::Layout& Q = qb::layout();
    if (!Q.has(qb::kPartLines) || Q.op_size > 64) return;
    uint32_t act[2] = {};
    if (!copy_guarded(act, ev.selectAction, 8)) return;
    const uint32_t player = g_program_entity(ev.programCtx);
    if (!player) return;
    const uintptr_t line_addr = reinterpret_cast<uintptr_t>(ev.dialogOption);
    Held h;
    h.kind = KILN_KNOW_LISTEN_DIALOGUE;
    h.player = player;
    h.npc = act[1];
    h.line = act[0];
    h.requirement = game_query(line_addr + Q.line_requirement);
    uintptr_t base = 0;
    uint32_t n = 0;
    const uint32_t ctx = g_context(player);
    if (blob(line_addr + Q.line_ops, &base, &n) && base && n <= 8) {
        for (uint32_t i = 0; i < n; ++i) {
            uint8_t e[64] = {};
            if (!copy_guarded(e, reinterpret_cast<const void*>(base + uint64_t{i} * Q.op_size), Q.op_size)) break;
            KilnKnowledgeOp o{};
            std::memcpy(&o.id, e + Q.op_id, 4);
            o.type = e[Q.op_type];
            std::memcpy(&o.value, e + Q.op_value, 4);
            o.context = ctx;
            h.ops.push_back(o);
        }
    }
    h.ops.push_back(KilnKnowledgeOp{act[0], KILN_KNOW_BOOL, {}, 1u, ctx});  // "line heard" (the line id itself)
    h.held_step = g_step.load();
    {
        std::lock_guard lock(g_mu);
        h.id = g_next_held.fetch_add(1);
        g_held.push_back(std::move(h));
        g_held_count.store(static_cast<uint32_t>(g_held.size()), std::memory_order_release);
    }
    c_held.fetch_add(1);
    ev.dialogOption = nullptr;
}

std::vector<uint32_t> parse_ids_locked();
void read_settings_file(bool log);

// ------------------------------------------------------------------------------------------- program ----------
KilnHandle g_prog = 0;
int32_t s_evq = -1, s_queue = -1;
struct DlgRec {
    KilnEntity npc, player;
    uint32_t line, kind;
};
std::vector<DlgRec> g_dlg;  // g_mu
std::atomic<uint32_t> g_dlg_count{0};

void walk_events(const uint8_t* q) {
    // ServerSelectDialogOptionEvent with the build's layout (by name): off, no dialogue events
    const qb::Layout& Q = qb::layout();
    if (!q || L.evq_count < 0 || !Q.has(qb::kPartEvents) || Q.ev_size > 64) return;
    uint32_t n = 0;
    if (!rd(reinterpret_cast<uintptr_t>(q) + L.evq_count, &n) || n == 0 || n > 4096) return;
    uintptr_t blocks = 0;
    uint16_t idx = 0;
    if (!rd(reinterpret_cast<uintptr_t>(q) + L.evq_blocks, &blocks) || !rd(reinterpret_cast<uintptr_t>(q) + L.evq_first, &idx))
        return;
    const uint64_t bs = 1ull << L.evq_shift;
    uintptr_t block = idx ? blocks + (idx - 1) * bs : 0;
    uint32_t off = 0;
    const uint32_t kRec = Q.ev_size;
    std::vector<DlgRec> out;
    for (uint32_t i = 0; i < n; ++i) {
        if (off + kRec > bs - 8) {
            uint16_t nx = 0;
            if (!block || !rd(block + L.evq_next, &nx)) return;
            block = nx ? blocks + (nx - 1) * bs : 0;
            off = 0;
        }
        if (!block) return;
        uint8_t e[64] = {};
        if (!copy_guarded(e, reinterpret_cast<const void*>(block + 8 + off), kRec)) return;
        DlgRec r{};
        std::memcpy(&r.npc, e + Q.ev_npc, 4);
        std::memcpy(&r.player, e + Q.ev_player, 4);
        std::memcpy(&r.line, e + Q.ev_option, 4);
        r.kind = e[Q.ev_type];
        out.push_back(r);
        off += kRec;
    }
    std::lock_guard lock(g_mu);
    for (auto& r : out)
        if (g_dlg.size() < 4096) g_dlg.push_back(r);
    g_dlg_count.store(static_cast<uint32_t>(g_dlg.size()), std::memory_order_release);
}

void KILN_CALL prog_each(KilnProgramCtx*, uint64_t* iter, KilnEntity, void*) {
    if (s_evq >= 0) walk_events(reinterpret_cast<const uint8_t*>(iter[s_evq]));
    if (g_changes_ok.load(std::memory_order_relaxed) || s_queue < 0) return;
    // fallback: grants through the game's queue (applied in the next step's knowledge update)
    void* queue = reinterpret_cast<void*>(iter[s_queue]);
    if (!queue) return;
    struct InFlightGuard {
        bool active = false;
        ~InFlightGuard() {
            if (active) g_apply_in_flight.fetch_sub(1, std::memory_order_release);
        }
    } in_flight;
    std::deque<Req> todo;
    if (g_pending_count.load(std::memory_order_acquire) != 0) {
        g_apply_in_flight.fetch_add(1, std::memory_order_acq_rel);
        in_flight.active = true;
        std::lock_guard lock(g_mu);
        for (auto it = g_pending.begin(); it != g_pending.end();) {
            if (it->r.op == KILN_KNOW_OP_GRANT) {
                todo.push_back(*it);
                it = g_pending.erase(it);
            } else {
                ++it;
            }
        }
        g_pending_count.store(static_cast<uint32_t>(g_pending.size()), std::memory_order_release);
    }
    if (todo.empty()) return;
    std::vector<Done> done;
    for (const Req& q : todo) {
        alignas(8) uint8_t op[16] = {};
        std::memcpy(op, &q.r.id, 4);
        op[4] = q.type;
        const uint32_t v = q.type == KILN_KNOW_BOOL ? 1u : q.r.value;
        std::memcpy(op + 8, &v, 4);
        const uint32_t ctx = q.r.target ? g_context(q.r.target) : 0u;
        std::memcpy(op + 12, &ctx, 4);
        Done d;
        d.cb = q.r.callback;
        d.owner = q.owner, d.value = q.r.value, d.session = q.session;
        d.user = q.r.user;
        d.res.size = sizeof d.res;
        d.res.op = q.r.op;
        d.res.request = q.id;
        d.res.target = q.r.target;
        d.res.id = q.r.id;
        d.res.step = g_step.load();
        if (q.character_left()) {
            d.res.status = KILN_ERR_UNAVAILABLE;
            res_reason(d.res, "player %u left before the change", q.r.target);
        } else if (g_push(queue, op)) {
            d.res.status = KILN_OK;
            res_reason(d.res, "queued through KnowledgeTriggerQueue (fallback): before/after not measured");
        } else {
            d.res.status = KILN_ERR_BUFFER_TOO_SMALL;
            res_reason(d.res, "KnowledgeTriggerQueue is full");
        }
        done.push_back(d);
    }
    std::lock_guard lock(g_mu);
    for (auto& d : done) g_done.push_back(d);
    g_done_count.store(static_cast<uint32_t>(g_done.size()), std::memory_order_release);
}

const KilnStr kEvIn[] = {{"ServerSelectDialogOptionEvent", 29}};
const KilnStr kSingRead[] = {{"G38Knowledge", 12}};
const KilnStr kSingWrite[] = {{"KnowledgeTriggerQueue", 21}};

void register_program() {
    W = static_cast<const KilnWorldApi*>(g_api->service(kstr(KILN_WORLD_SERVICE), 1));
    if (!W || W->header.size < sizeof(KilnWorldApi)) {
        W = nullptr;
        set_reason("kiln.world is not available: no dialogue events, no fallback grants");
        return;
    }
    KilnProgramDesc d{};
    d.size = sizeof d;
    d.flags = KILN_PROGRAM_SYSTEM | KILN_PROGRAM_HOST_ONLY;
    d.name = kstr("kiln_knowledge");
    d.each = &prog_each;
    d.singletons_read = KilnNames{kSingRead, 1, 0};
    d.singletons_read_optional = 0x1u;
    d.singletons_write = KilnNames{kSingWrite, 1, 0};
    d.singletons_write_optional = 0x1u;
    const bool events = L.evq_count >= 0 && g_dialogue_ok;
    if (events) d.events_in = KilnNames{kEvIn, 1, 0};
    if (W->register_program(g_owner, &d, &g_prog) != KILN_OK) {
        set_reason("kiln.world refused the program kiln_knowledge");
        g_prog = 0;
        return;
    }
    s_queue = W->program_slot(g_prog, KILN_SLOT_SINGLETON, kSingWrite[0]);
    if (events) s_evq = W->program_slot(g_prog, KILN_SLOT_EVENT_IN, kEvIn[0]);
    KI("program kiln_knowledge accepted (dialogue events slot %d, queue slot %d)", s_evq, s_queue);
}

// ------------------------------------------------------------------------------------------- world setup ------
void setup_world() {
    const uintptr_t world = g_api->server_world();
    if (!world) {
        g_world_ok = false;
        return;
    }
    if (g_w.looked && g_w.world == world) return;
    g_w = World{};
    g_w.world = world;
    g_w.looked = true;
    g_w.g38 = g_api->singleton(world, kstr("G38Knowledge"));
    g_w.queue = g_api->singleton(world, kstr("KnowledgeTriggerQueue"));
    g_w.journal = g_api->singleton(world, kstr("g38_journal::JournalRegistry"));
    g_w.npcreg = g_api->singleton(world, kstr("NpcRegistry"));
    uintptr_t reg = 0, data = 0, res = 0;
    if (!g_w.g38 || !rd(g_w.g38 + L.system, &reg) || !reg || !rd(reg + L.reg_data, &data) || !data ||
        !rd(data + L.data_resource, &res) || !res) {
        set_reason("G38Knowledge / its registry not found in this world");
        g_world_ok = false;
        return;
    }
    g_w.reg = reg;
    g_w.resource = res;
    uint32_t wn = 0, pn = 0;
    rd(res + 8 + 4, &wn);                     // worldKnowledge.keys count
    rd(res + L.data_player_map + 8 + 4, &pn);  // playerKnowledge.keys count
    g_w.world_objects = wn;
    g_w.player_objects = pn;
    g_res_any.store(res, std::memory_order_release);
    g_reg_any.store(reg, std::memory_order_release);
    uint64_t cap = 0;
    uint32_t cnt = 0;
    rd(reg + L.world_map + L.block_cap, &cap);
    rd(reg + L.world_map + L.block_count, &cnt);
    g_world_ok = true;
    g_world_sh = Shadow{};
    for (auto& s : g_block_sh) s = Shadow{};
    for (auto& r : g_rec_seen) r.store(false, std::memory_order_release);
    for (auto& v : g_rec_mark_ver) v.store(0, std::memory_order_relaxed);
    for (auto& v : g_idle_rec_ver) v.store(0, std::memory_order_relaxed);
    g_catalog_built.store(catalog_ready(), std::memory_order_release);
    KI("world %p: registry %p, GameKnowledgeResource %u world + %u player objects, world map %u entries (capacity "
       "%llu), %u player blocks, queue %p, journal %p, NpcRegistry %p",
       reinterpret_cast<void*>(world), reinterpret_cast<void*>(reg), wn, pn, cnt, static_cast<unsigned long long>(cap),
       block_count(reg), reinterpret_cast<void*>(g_w.queue), reinterpret_cast<void*>(g_w.journal),
       reinterpret_cast<void*>(g_w.npcreg));
    KI("GameKnowledgeResource %p (registry data %p + 0x%llx) %s", reinterpret_cast<void*>(res), reinterpret_cast<void*>(data),
       static_cast<unsigned long long>(L.data_resource), knowledge_resource_origin(res).c_str());
    if (!g_w.journal) KW("singleton g38_journal::JournalRegistry not found: no journal");
    if (!g_w.npcreg) KW("singleton NpcRegistry not found: no NPC roster");
}

uint64_t g_lab_blocks = 0;  // only blocks activated by t_lab_record in this world

void world_reset() {
    g_lab_blocks = 0;
    g_world_ok = false;
    g_applying = false;
    g_reg_any = 0;
    g_res_any = 0;
    g_w = World{};
    g_catalog_built.store(false, std::memory_order_release);
    catalog_clear();
    {
        std::vector<KilnKnowledgeCatchUpStatus> ended;
        std::lock_guard lock(g_cu_mu);
        g_book.stop_all(g_step.load(), "the world stopped");
        g_book.retire(&ended);
        g_cu_live = 0;
        for (const auto& st : ended)
            KI("catch-up %llu for player %u: failed, the world stopped (%u of %u ids reached, %u grants applied)",
               static_cast<unsigned long long>(st.id), st.target, st.reached, st.entries, st.applied);
    }
    for (auto& r : g_rec_seen) r = false;
    for (auto& v : g_rec_mark_ver) v.store(0, std::memory_order_relaxed);
    for (auto& v : g_idle_rec_ver) v.store(0, std::memory_order_relaxed);
    guard_player_left(0);
    std::lock_guard lock(g_mu);
    g_world_sh = Shadow{};
    for (auto& s : g_block_sh) s = Shadow{};
    for (auto& q : g_pending) {
        Done d;
        d.res.size = sizeof d.res;
        d.res.op = q.r.op;
        d.res.request = q.id;
        d.res.target = q.r.target;
        d.res.id = q.r.id;
        d.res.status = KILN_ERR_UNAVAILABLE;
        res_reason(d.res, "the world stopped before the change was applied");
        d.cb = q.r.callback;
        d.owner = q.owner, d.value = q.r.value, d.session = q.session;
        d.user = q.r.user;
        g_done.push_back(d);
    }
    g_pending.clear();
    g_done_count.store(static_cast<uint32_t>(g_done.size()), std::memory_order_release);
    g_pending_count.store(0, std::memory_order_release);
    g_held.clear();
    g_held_count.store(0, std::memory_order_release);
    g_dlg.clear();
    g_dlg_count.store(0, std::memory_order_release);
    g_sources.clear();
    g_sources_count.store(0, std::memory_order_release);
}

// ------------------------------------------------------------------------------------------- held decisions ---
void resolve_held(uint64_t step) {
    if (!g_w.reg || g_held_count.load(std::memory_order_acquire) == 0) return;
    std::vector<Held> todo;
    {
        std::lock_guard lock(g_mu);
        for (auto it = g_held.begin(); it != g_held.end();) {
            Held& h = *it;
            const bool listening = (g_listen.load() & h.kind) != 0;
            if (!h.announced) {
                ++it;
                continue;  // announced first (below), decided from the next pass on
            }
            const bool due = h.due || !listening || step >= h.held_step + 8;
            if (!due) {
                ++it;
                continue;
            }
            todo.push_back(std::move(h));
            it = g_held.erase(it);
        }
        g_held_count.store(static_cast<uint32_t>(g_held.size()), std::memory_order_release);
    }
    for (Held& h : todo) {
        bool allow;
        if (h.decision != KILN_KNOW_DEFAULT) allow = h.decision == KILN_KNOW_ALLOW;
        else if (h.kind == KILN_KNOW_LISTEN_CLIENT) allow = false;  // held only by the veto: dropped
        else allow = !(g_check.load() && (h.checks & (KILN_KNOW_CHECK_REQUIREMENT | KILN_KNOW_CHECK_DISTANCE)));
        bool pushed = true;
        if (allow) {
            for (const KilnKnowledgeOp& o : h.ops) {
                alignas(8) uint8_t op[16] = {};
                std::memcpy(op, &o.id, 4);
                op[4] = o.type;
                std::memcpy(op + 8, &o.value, 4);
                std::memcpy(op + 12, &o.context, 4);
                pushed = g_w.queue && g_push(reinterpret_cast<void*>(g_w.queue), op) && pushed;
            }
        } else {
            c_dropped.fetch_add(h.kind == KILN_KNOW_LISTEN_DIALOGUE ? 1 : 0);
        }
        std::lock_guard lock(g_mu);
        KilnKnowledgeEvent ev{};
        ev.kind = KILN_KNOW_EVENT_RESOLVED;
        ev.target = h.player;
        ev.npc = h.npc;
        ev.id = h.kind == KILN_KNOW_LISTEN_DIALOGUE ? h.line : (h.ops.empty() ? 0 : h.ops[0].id);
        ev.request = h.id;
        ev.old_value = h.kind;
        ev.new_value = allow && pushed ? 1u : 0u;
        ev.flags = h.due ? 1u : 0u;
        emit(ev);
        if (allow && !pushed) KW("held entry %llu: KnowledgeTriggerQueue full, part of it was lost", static_cast<unsigned long long>(h.id));
    }
}

// The checks of a held dialogue line (tick thread, Post) and its announcement.
void announce_held() {
    if (g_held_count.load(std::memory_order_acquire) == 0) return;
    std::lock_guard lock(g_mu);
    for (Held& h : g_held) {
        if (h.announced) continue;
        h.announced = true;
        if (h.kind == KILN_KNOW_LISTEN_DIALOGUE) {
            if (h.requirement.id && g_journal_ok && g_w.g38) {
                uint8_t ok = 0;
                const int err = g_query_eval(reinterpret_cast<void*>(g_w.g38), &h.requirement, h.player,
                                             KILN_KNOW_MODE_PLAYER, &ok);
                if (err) h.checks |= KILN_KNOW_CHECK_ERROR;
                else if (!ok) h.checks |= KILN_KNOW_CHECK_REQUIREMENT;
            }
            KilnVec3 a{}, b{};
            if (W && W->position(h.player, &a) == KILN_OK && W->position(h.npc, &b) == KILN_OK) {
                const double dx = a.x - b.x, dy = a.y - b.y, dz = a.z - b.z;
                h.distance = static_cast<float>(std::sqrt(dx * dx + dy * dy + dz * dz));
                if (g_set.dialogue_range > 0 && h.distance > g_set.dialogue_range) h.checks |= KILN_KNOW_CHECK_DISTANCE;
            } else {
                h.checks |= KILN_KNOW_CHECK_ERROR;
            }
            KilnKnowledgeEvent ev{};
            ev.kind = KILN_KNOW_EVENT_DIALOGUE_HELD;
            ev.target = h.player;
            ev.npc = h.npc;
            ev.id = h.line;
            ev.request = h.id;
            ev.flags = h.checks;
            ev.extra = static_cast<uint32_t>(h.ops.size());
            ev.distance = h.distance;
            emit(ev);
        }
    }
}

// ------------------------------------------------------------------------------------------- settings ---------
std::string lower(std::string s) {
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return s;
}
bool parse_raw_id(const std::string& s, uint32_t* out) {
    if (s.empty()) return false;
    char* end = nullptr;
    unsigned long long v = 0;
    if (s.size() > 2 && s[0] == '0' && (s[1] == 'x' || s[1] == 'X')) v = std::strtoull(s.c_str() + 2, &end, 16);
    else v = std::strtoull(s.c_str(), &end, 10);
    if (!end || *end || v > 0xffffffffull) return false;
    *out = static_cast<uint32_t>(v);
    return true;
}

// The allow list from the file's names + ids and the runtime list (g_mu held).
void rebuild_allow_locked() {
    g_allow.clear();
    for (uint32_t id : g_allow_runtime) g_allow.insert(id);
    for (const std::string& n : g_allow_names) {
        uint32_t id = 0;
        if (parse_raw_id(n, &id)) {
            g_allow.insert(id);
            continue;
        }
        KilnKnowledgeName kn{};
        if (catalog_ready() && catalog_resolve(lower(n), &kn) && kn.kind == KILN_KNOW_NAME_KNOWLEDGE) g_allow.insert(kn.id);
    }
}

void read_settings_file(bool log) {
    if (g_cfg_path.empty()) return;
    std::error_code ec;
    const auto t = std::filesystem::last_write_time(g_cfg_path, ec);
    if (ec) {
        if (log) KI("settings: %s not found; security checks off (the defaults)", reinterpret_cast<const char*>(g_cfg_path.u8string().c_str()));
        return;
    }
    if (!log && t == g_cfg_time) return;
    g_cfg_time = t;
    try {
        std::ifstream f(g_cfg_path);
        const auto j = nlohmann::json::parse(f, nullptr, true, true);
        if (!j.is_object()) throw std::runtime_error("not an object");
        std::lock_guard lock(g_mu);
        g_set.veto_client = j.value("vetoClientKnowledge", false);
        g_set.check_dialogue = j.value("checkDialogue", false);
        g_set.log_client = j.value("logClientKnowledge", true);
        g_set.dialogue_range = static_cast<float>(j.value("dialogueRange", 12.0));
        g_allow_names.clear();
        if (j.contains("allowClientKnowledge") && j["allowClientKnowledge"].is_array())
            for (const auto& v : j["allowClientKnowledge"]) {
                if (v.is_string()) g_allow_names.push_back(v.get<std::string>());
                else if (v.is_number_unsigned()) g_allow_names.push_back(std::to_string(v.get<uint64_t>()));
            }
        rebuild_allow_locked();
        update_flags_locked();
        KI("settings: vetoClientKnowledge %s, checkDialogue %s (range %.1f m), %zu allowed ids, logClientKnowledge %s",
           g_set.veto_client ? "ON" : "off", g_set.check_dialogue ? "ON" : "off", g_set.dialogue_range, g_allow.size(),
           g_set.log_client ? "on" : "off");
    } catch (const std::exception& e) {
        KW("settings: %s is unreadable (%s); keeping the previous values", reinterpret_cast<const char*>(g_cfg_path.u8string().c_str()), e.what());
    }
}

std::string api_path(int kind) {
    char b[1024];
    size_t n = 0;
    if (g_api->path(kind, b, sizeof b, &n) != KILN_OK) return {};
    return std::string(b, n);
}

// ------------------------------------------------------------------------------------------- ticks ------------
void KILN_CALL on_pre(const KilnTickInfo* tick, void*) {
    g_step = tick->step;
    if (!g_know_ok) return;
    setup_world();
    if (g_world_ok && tick->step % 300 == 0) read_settings_file(false);  // only re-reads when the file changed
}

bool call_done(KilnKnowledgeDoneFn cb, const KilnKnowledgeResult* r, void* user) {
    __try {
        cb(r, user);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

const KilnPlayersGateInternalApi* players_gate() {
    static std::atomic<const KilnPlayersGateInternalApi*> t{nullptr};  // kiln-players publishes it: looked up until found
    if (const auto* have = t.load(std::memory_order_acquire)) return have;
    if (!g_api) return nullptr;
    const auto* c = static_cast<const KilnPlayersGateInternalApi*>(g_api->service(
        KilnStr{KILN_PLAYERS_GATE_INTERNAL_SERVICE, sizeof(KILN_PLAYERS_GATE_INTERNAL_SERVICE) - 1}, KILN_PLAYERS_GATE_INTERNAL_VERSION));
    if (!c || c->header.version != KILN_PLAYERS_GATE_INTERNAL_VERSION || c->header.size < sizeof(KilnPlayersGateInternalApi)) return nullptr;
    t.store(c, std::memory_order_release);
    return c;
}

void deliver_done() {
    if (g_done_count.load(std::memory_order_acquire) == 0) return;
    std::vector<Done> done;
    {
        std::lock_guard lock(g_mu);
        done.swap(g_done);
        g_done_count.store(0, std::memory_order_release);
        for (const Done& d : done) {
            if (d.game) continue;
            g_results.push_back(d.res);
            if (g_results.size() > 256) g_results.pop_front();
            if (d.res.status == KILN_OK) c_applied.fetch_add(1);
            else c_failed.fetch_add(1);
        }
    }
    // the Gate's playerState (kiln-players.dll) is told a mod's grant or revoke for a player: an action, noted under the
    // mod (counted per action and mod in Conflicts, never reverted: the old call keeps its behaviour; lane G8). While mods'
    // lists hold knowledge of a player it is told every other change too, each in its place among the callbacks: the binder's
    // own requests come back through those, and what came before or after a change decides whose the entry is.
    // Not once the character has left: the next one on the entity asked for nothing
    const auto* pg = players_gate();
    const bool every = g_tell_game.load(std::memory_order_acquire);
    for (const Done& d : done) {
        if (pg && d.res.target && (every || (d.owner && d.res.op != KILN_KNOW_OP_SET)) &&
            (!d.session || session_of(d.res.target) == d.session))
            pg->knowledge_done(d.owner, d.res.target, d.res.id, d.value, d.res.op, d.res.status == KILN_OK ? 1u : 0u,
                               KilnStr{d.res.reason, std::strlen(d.res.reason)});
        if (d.cb && !call_done(d.cb, &d.res, d.user))
            KW("a knowledge result callback faulted (request %llu)", static_cast<unsigned long long>(d.res.request));
    }
}

// The step's withholdings (note_withheld) as KILN_KNOW_EVENT_XP_WITHHELD, each knowledge id with its player object's
// experience value id (fill_info: the static object, 0 when it does not read). Also without a world: notes of the step a
// world stopped in are still posted.
void post_withheld() {
    const uint64_t lost = g_withheld_lost.load(std::memory_order_acquire);
    const uint64_t seen = g_withheld_lost_seen.load(std::memory_order_relaxed);
    if (lost != seen) {
        KW("experience guard: %llu withholdings were not posted as events (more than %zu in a step)",
           static_cast<unsigned long long>(lost - seen), kWithheldMax);
        g_withheld_lost_seen.store(lost, std::memory_order_relaxed);
    }
    if (g_withheld_pending.load(std::memory_order_acquire) == 0) return;
    std::vector<Withheld> now;
    {
        std::lock_guard lock(g_withheld_mu);
        if (g_withheld.empty()) {
            g_withheld_pending.store(0, std::memory_order_release);
            return;
        }
        now.swap(g_withheld);
        g_withheld_ids.clear();
        g_withheld_pending.store(0, std::memory_order_release);
    }
    std::vector<KilnKnowledgeEvent> events;
    events.reserve(now.size());
    for (const Withheld& w : now) {
        KilnKnowledgeEvent e{};
        e.kind = KILN_KNOW_EVENT_XP_WITHHELD;
        e.target = w.player;
        e.id = w.id;
        e.flags = w.flags;
        e.request = w.entries;
        if (w.flags & KILN_KNOW_WITHHELD_QUEST_REWARD) {
            e.old_value = w.amount;
            e.new_value = w.source;
        } else {
            KilnKnowledgeInfo i{};
            i.size = sizeof i;
            if (fill_info(w.id, &i) == KILN_OK) e.extra = i.experience_id;
        }
        events.push_back(e);
    }
    std::lock_guard lock(g_mu);
    for (const KilnKnowledgeEvent& e : events) emit(e);
}

// True when kiln.knowledge has Post work on this step (kiln.internal.tick.post lazy WaitWorldJobs gate).
// Reads only lock-free atomics and tick-thread flags; never touches game memory written by world jobs.
uint32_t KILN_CALL want_post(const KilnTickInfo* tick, void*) {
    if (g_withheld_pending.load(std::memory_order_acquire) != 0 ||
        g_withheld_lost.load(std::memory_order_acquire) != g_withheld_lost_seen.load(std::memory_order_relaxed))
        return 1u;
    // Read pending -> in_flight -> done in handoff order so a concurrent apply_queue_after / prog_each transition
    // (in_flight++ -> pending=0 -> done++ -> in_flight--) can never slip between checks.
    if (g_pending_count.load(std::memory_order_acquire) != 0 ||
        g_apply_in_flight.load(std::memory_order_acquire) != 0 ||
        g_done_count.load(std::memory_order_acquire) != 0)
        return 1u;
    if (!g_know_ok.load(std::memory_order_relaxed) || !g_world_ok.load(std::memory_order_relaxed) || !g_w.reg) return 0u;
    const uint64_t step = tick ? tick->step : g_step.load(std::memory_order_relaxed);
    if (!g_catalog_built.load(std::memory_order_acquire) && (step % 8) == 0) return 1u;
    if (g_held_count.load(std::memory_order_acquire) != 0 ||
        g_veto.load(std::memory_order_acquire) || g_check.load(std::memory_order_acquire) ||
        (g_listen.load(std::memory_order_acquire) & KILN_KNOW_LISTEN_DIALOGUE) != 0 ||
        g_dlg_count.load(std::memory_order_acquire) != 0 || g_sources_count.load(std::memory_order_acquire) != 0)
        return 1u;
    if (g_cu_live.load(std::memory_order_acquire) != 0 || g_cu_notes_count.load(std::memory_order_acquire) != 0)
        return 1u;
    if (g_changes_ok.load(std::memory_order_relaxed) &&
        (g_events_observed.load(std::memory_order_acquire) || g_guard_count.load(std::memory_order_acquire) != 0))
        return 1u;
    if ((g_rows_on.load(std::memory_order_relaxed) && !g_changes_ok.load(std::memory_order_relaxed)) ||
        (g_xp_rows_on.load(std::memory_order_relaxed) && g_xp_faulted.load(std::memory_order_relaxed)) ||
        (g_quest_rows_on.load(std::memory_order_relaxed) && g_quest_state.load(std::memory_order_relaxed) < 0))
        return 1u;
    return 0u;
}

void KILN_CALL on_post(const KilnTickInfo* tick, void*) {
    g_step = tick->step;
    post_withheld();
    if (!g_know_ok || !g_world_ok || !g_w.reg) {
        deliver_done();
        return;
    }
    if (!g_catalog_built.load(std::memory_order_acquire) && (tick->step % 8) == 0) {
        if (!catalog_ready()) {
            catalog_build(g_w.npcreg, g_w.journal);
            std::lock_guard lock(g_mu);
            rebuild_allow_locked();
        }
        g_catalog_built.store(catalog_ready(), std::memory_order_release);
    }
    // pending requests that no apply took: they wait while the world loads (the game's knowledge update starts when
    // the world runs; a change before that would land in an empty map), then fail after 50 steps
    if (g_pending_count.load(std::memory_order_acquire) != 0) {
        const uint64_t wait = g_changes_ok && !g_applying ? kLoadWait : kApplyWait;
        std::lock_guard lock(g_mu);
        for (auto it = g_pending.begin(); it != g_pending.end();) {
            if (tick->step > it->submitted + wait) {
                Done d;
                d.res.size = sizeof d.res;
                d.res.op = it->r.op;
                d.res.request = it->id;
                d.res.target = it->r.target;
                d.res.id = it->r.id;
                d.res.status = KILN_ERR_UNAVAILABLE;
                res_reason(d.res, "not applied within %llu steps (the game's knowledge update did not run)",
                           static_cast<unsigned long long>(wait));
                d.cb = it->r.callback;
                d.owner = it->owner, d.value = it->r.value, d.session = it->session;
                d.user = it->r.user;
                g_done.push_back(d);
                it = g_pending.erase(it);
            } else {
                ++it;
            }
        }
        g_pending_count.store(static_cast<uint32_t>(g_pending.size()), std::memory_order_release);
        g_done_count.store(static_cast<uint32_t>(g_done.size()), std::memory_order_release);
    }
    deliver_done();
    // change events of this step (the offsets exist with quests.changes; the world map once it holds the save's).
    // Skipped completely when no event observer or experience guard is active (character-record tracking for catch-ups
    // runs unconditionally in observe_records_idle() inside on_apply_queue_after(), so catch-ups never leave stale
    // shadows behind when returning to idle). When active, check cheap version words first and take g_mu only when a
    // map actually changed or needs its baseline.
    const bool scan_events = g_events_observed.load(std::memory_order_acquire);
    const bool scan_guard = g_guard_count.load(std::memory_order_acquire) != 0;
    if (g_changes_ok && (scan_events || scan_guard)) {
        const uintptr_t reg = g_w.reg;
        if (scan_events && g_applying) {
            uint16_t wver = 0;
            if (!g_world_sh.valid || (rd(reg + L.world_version, &wver) && wver != g_world_sh.version)) {
                std::lock_guard lock(g_mu);
                scan_changes(reg + L.world_map, reg + L.world_changes, reg + L.world_version, 0, g_world_sh, true);
            }
        }
        uint8_t single = 0;
        uintptr_t blocks = 0;
        uint64_t nblocks = 0;
        const bool have_blocks = rd(reg + L.single, &single) && rd(reg + L.blocks, &blocks) &&
                                 rd(reg + L.blocks + 8, &nblocks) && nblocks <= 64;
        const uint32_t nb = have_blocks ? (single ? 1u : static_cast<uint32_t>(nblocks)) : 0u;
        for (uint32_t i = 0; i < nb; ++i) {
            const KilnEntity e = i + 1;
            const uintptr_t b =
                (blocks && i < nblocks) ? blocks + static_cast<uintptr_t>(i) * static_cast<uintptr_t>(L.stride) : 0;
            uint8_t valid = 0;
            const bool alive = b && rd(b + L.block_valid, &valid) && valid != 0;
            Shadow& sh = g_block_sh[i];
            if (!alive) {
                if (sh.valid) sh = Shadow{};
                if (scan_guard) guard_player_left(e);  // also when the player left before their first shadow was established
                g_rec_seen[i] = false;
                g_rec_mark_ver[i].store(0, std::memory_order_relaxed);
                g_idle_rec_ver[i].store(0, std::memory_order_relaxed);
                continue;
            }
            if (!scan_events) continue;  // guard-only mode only needed player-left detection above
            if (!sh.valid) {
                fill_shadow(b, b + L.block_version, sh);
                // Do not clear g_rec_seen[i] here: observe_records_idle() may have already seen this player's
                // character record while Post was idle or during this step; !alive / world_reset() clear it on leave.
                KI("player %u: knowledge map %zu set entries (the change events' baseline)", e, sh.v.size());
                continue;
            }
            uint16_t bver = 0;
            if (rd(b + L.block_version, &bver) && bver != sh.version) {
                std::lock_guard lock(g_mu);
                scan_changes(b, b + L.block_changes, b + L.block_version, e, sh, false);
            }
        }
    }
    if (g_sources_count.load(std::memory_order_acquire) != 0) {
        std::lock_guard lock(g_mu);
        g_sources.clear();
        g_sources_count.store(0, std::memory_order_release);
    }
    if (g_dlg_count.load(std::memory_order_acquire) != 0) {
        std::lock_guard lock(g_mu);
        // dialogue events seen by the program this step
        for (const DlgRec& r : g_dlg) {
            KilnKnowledgeEvent ev{};
            ev.kind = KILN_KNOW_EVENT_DIALOGUE;
            ev.target = r.player;
            ev.npc = r.npc;
            ev.id = r.line;
            ev.old_value = r.kind;
            emit(ev);
            c_dlg.fetch_add(1);
        }
        g_dlg.clear();
        g_dlg_count.store(0, std::memory_order_release);
    }
    catch_up_post(g_w.reg, tick->step);
    if (g_rows_on.load(std::memory_order_relaxed) && !g_changes_ok) {
        g_rows_on.store(false, std::memory_order_relaxed);
        report_share_rows();
    }
    if (g_xp_rows_on.load(std::memory_order_relaxed) && g_xp_faulted) {
        g_xp_rows_on.store(false, std::memory_order_relaxed);
        report_share_rows();
    }
    if (g_quest_rows_on.load(std::memory_order_relaxed) && g_quest_state.load() < 0) {
        g_quest_rows_on.store(false, std::memory_order_relaxed);
        report_share_rows();
    }
    announce_held();
    resolve_held(tick->step);
}

void KILN_CALL on_world(const KilnWorldEvent* e, void*) {
    roster_world_event(e);  // both worlds: their roster snapshots and second pages end with them
    if (e->kind != KILN_WORLD_SERVER) return;
    if (e->event == KILN_WORLD_STOPPING) {
        KI("server world stopping: knowledge state dropped");
        world_reset();
    }
}

// ------------------------------------------------------------------------------------------- the table --------
bool tick_thread() { return g_api->on_tick_thread(); }

KilnResult KILN_CALL t_status(KilnKnowledgeStatus* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    KilnKnowledgeStatus s{};
    s.size = sizeof s;
    s.knowledge = g_know_ok;
    s.changes = g_changes_ok;
    s.journal = g_journal_ok;
    s.npc = g_npc_ok;
    s.dialogue = g_dialogue_ok && s_evq >= 0;
    s.client_input = g_input_ok;
    if (W && g_prog) {
        KilnProgramInfo pi{};
        pi.size = sizeof pi;
        s.program = W->program_info(g_prog, &pi) == KILN_OK && pi.state == KILN_PROGRAM_ACTIVE;
    }
    s.world = g_world_ok;
    s.applying = g_applying;
    s.world_objects = g_w.world_objects;
    s.player_objects = g_w.player_objects;
    const uintptr_t reg = g_reg_any.load();
    if (reg) {
        rd(reg + L.world_map + L.block_count, &s.world_entries);
        const uint32_t nb = block_count(reg);
        for (uint32_t i = 0; i < nb; ++i) s.players += player_block(reg, i + 1) != 0;
    }
    s.npcs = catalog_count(KILN_KNOW_CAT_NPCS);
    s.quests = catalog_count(KILN_KNOW_CAT_QUESTS);
    s.queries = catalog_count(KILN_KNOW_CAT_QUERIES);
    s.submitted = c_submitted;
    s.applied = c_applied;
    s.failed = c_failed;
    s.changes_seen = c_changes;
    s.client_ops = c_client;
    s.client_vetoed = c_vetoed;
    s.dialogue_events = c_dlg;
    s.dialogue_held = c_held;
    s.dialogue_dropped = c_dropped;
    s.last_seq = g_seq;
    s.queue_max = g_queue_max;
    {
        std::lock_guard lock(g_mu);
        s.pending = static_cast<uint32_t>(g_pending.size());
        std::snprintf(s.reason, sizeof s.reason, "%s", g_reason.c_str());
    }
    const uint32_t size = out->size ? std::min<uint32_t>(out->size, sizeof s) : sizeof s;
    std::memcpy(out, &s, size);
    out->size = size;
    return KILN_OK;
}

KilnResult KILN_CALL t_info(uint32_t id, KilnKnowledgeInfo* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_know_ok || !g_res_any) return KILN_ERR_UNAVAILABLE;
    return fill_info(id, out);
}

KilnResult KILN_CALL t_get(KilnEntity target, uint32_t id, KilnKnowledgeState* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!g_know_ok || !g_world_ok || !g_w.reg) return KILN_ERR_UNAVAILABLE;
    KilnKnowledgeState s{};
    s.size = sizeof s;
    s.target = target;
    s.id = id;
    s.step = g_step;
    s.type = target ? object_type(player_object(id)) : object_type(world_object(id));
    s.new_mask = 0xff;
    const uint32_t size = out->size ? std::min<uint32_t>(out->size, sizeof s) : sizeof s;
    if (s.type == KILN_KNOW_NONE) {
        std::memcpy(out, &s, size);
        out->size = size;
        return KILN_ERR_NOT_FOUND;
    }
    MapView m = map_of(g_w.reg, target);
    if (!m.base) return KILN_ERR_UNAVAILABLE;
    uint64_t st = 0;
    bool present = false;
    if (!map_state(m, id, &st, &present)) return KILN_ERR_INTERNAL;
    s.value = static_cast<uint32_t>(st);
    s.new_mask = static_cast<uint8_t>(st >> 32);
    s.present = present;
    std::memcpy(out, &s, size);
    out->size = size;
    return KILN_OK;
}

// list and list_states: every set id of target's map; put(i, id, state) writes out[i] for the first cap of them.
template <class Put>
KilnResult list_map(KilnEntity target, bool out_null, uint32_t cap, uint32_t* count, Put&& put) {
    if (!count || (cap && out_null)) return KILN_ERR_INVALID_ARGUMENT;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!g_know_ok || !g_world_ok || !g_w.reg) return KILN_ERR_UNAVAILABLE;
    MapView m = map_of(g_w.reg, target);
    if (!m.base) return KILN_ERR_UNAVAILABLE;
    uint32_t n = 0;
    if (!map_each(m.base, [&](uint32_t id, uint64_t st) {
            if (!static_cast<uint32_t>(st)) return;
            if (n < cap) put(n, id, st);
            ++n;
        }))
        return KILN_ERR_INTERNAL;
    *count = n;
    return n > cap ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}

KilnResult KILN_CALL t_list(KilnEntity target, KilnKnowledgeEntry* out, uint32_t cap, uint32_t* count) {
    return list_map(target, !out, cap, count, [&](uint32_t i, uint32_t id, uint64_t st) {
        out[i] = KilnKnowledgeEntry{id, static_cast<uint32_t>(st)};
    });
}

// since 0.2.0-dev.32.14 (kf-api-fixes): list() with each id's type (the same source as info() and get()) and "new"
// markers. Before it a list's types were not there at all, and Kiln.Quests gave every listed state type None.
KilnResult KILN_CALL t_list_states(KilnEntity target, KilnKnowledgeListState* out, uint32_t cap, uint32_t* count) {
    return list_map(target, !out, cap, count, [&](uint32_t i, uint32_t id, uint64_t st) {
        KilnKnowledgeListState e{};
        e.id = id;
        e.value = static_cast<uint32_t>(st);
        e.new_mask = static_cast<uint8_t>(st >> 32);
        e.type = listed_type(target, id, &e.type_reason);
        out[i] = e;
    });
}

KilnResult KILN_CALL t_submit(KilnOwner owner, const KilnKnowledgeRequest* req, uint64_t* out_request) {
    if (!req || req->size < sizeof(KilnKnowledgeRequest) || req->op < KILN_KNOW_OP_GRANT || req->op > KILN_KNOW_OP_SET ||
        (req->flags & ~(static_cast<uint32_t>(KILN_KNOW_REQ_UNCHECKED) | static_cast<uint32_t>(KILN_KNOW_REQ_NO_EXPERIENCE))) != 0 ||
        ((req->flags & KILN_KNOW_REQ_NO_EXPERIENCE) && req->op != KILN_KNOW_OP_GRANT))
        return KILN_ERR_INVALID_ARGUMENT;
    // Admission and enqueue share the stop/drain lock: world_reset cannot return (freeing game memory) mid-read,
    // or drain the queue before this request enters it. Calls after stop see the cleared resource under this lock.
    std::lock_guard lock(g_mu);
    if (!g_know_ok || !g_res_any) return KILN_ERR_UNAVAILABLE;
    if (req->op != KILN_KNOW_OP_GRANT && !g_changes_ok) return KILN_ERR_UNAVAILABLE;
    // without the in-step apply a grant goes through the game's queue, where its XP cannot be told apart
    if ((req->flags & KILN_KNOW_REQ_NO_EXPERIENCE) && !(g_changes_ok && g_xp_ok)) return KILN_ERR_UNAVAILABLE;
    if (req->target > 1023) return KILN_ERR_INVALID_ARGUMENT;
    const uint8_t* o = req->target ? player_object(req->id) : world_object(req->id);
    const bool unchecked = (req->flags & KILN_KNOW_REQ_UNCHECKED) != 0 && req->op == KILN_KNOW_OP_GRANT;
    if (!o && !unchecked) return KILN_ERR_NOT_FOUND;
    const uint8_t type = o ? object_type(o) : static_cast<uint8_t>(KILN_KNOW_BOOL);
    if (o && type == KILN_KNOW_FLAGS && !(req->op == KILN_KNOW_OP_SET || (req->op == KILN_KNOW_OP_REVOKE && req->value == KILN_KNOW_ALL))) {
        if (req->value > 31 || !((object_flags(o) >> req->value) & 1)) return KILN_ERR_INVALID_ARGUMENT;
    }
    if (type == KILN_KNOW_COUNTER && req->op == KILN_KNOW_OP_GRANT && req->value == 0) return KILN_ERR_INVALID_ARGUMENT;
    if (req->target) {
        const uintptr_t reg = g_reg_any.load();
        if (!reg || !player_block(reg, req->target)) return KILN_ERR_UNAVAILABLE;
    }
    Req q;
    q.session = session_of(req->target);
    q.id = g_next_req.fetch_add(1);
    q.owner = owner;
    q.r = *req;
    q.submitted = g_step;
    q.type = type;
    if (g_pending.size() >= 4096) return KILN_ERR_BUFFER_TOO_SMALL;
    g_pending.push_back(q);
    g_pending_count.store(static_cast<uint32_t>(g_pending.size()), std::memory_order_release);
    c_submitted.fetch_add(1);
    if (out_request) *out_request = q.id;
    return KILN_OK;
}

KilnResult KILN_CALL t_result(uint64_t request, KilnKnowledgeResult* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mu);
    for (auto it = g_results.rbegin(); it != g_results.rend(); ++it)
        if (it->request == request) {
            const uint32_t size = out->size ? std::min<uint32_t>(out->size, sizeof *it) : sizeof *it;
            std::memcpy(out, &*it, size);
            out->size = size;
            return KILN_OK;
        }
    return KILN_ERR_NOT_FOUND;
}

KilnResult KILN_CALL t_grant(KilnOwner owner, KilnEntity target, uint32_t id, uint32_t value, uint64_t* out) {
    KilnKnowledgeRequest r{sizeof r, KILN_KNOW_OP_GRANT, target, id, value, 0, nullptr, nullptr};
    return t_submit(owner, &r, out);
}
KilnResult KILN_CALL t_revoke(KilnOwner owner, KilnEntity target, uint32_t id, uint32_t flag, uint64_t* out) {
    KilnKnowledgeRequest r{sizeof r, KILN_KNOW_OP_REVOKE, target, id, flag, 0, nullptr, nullptr};
    return t_submit(owner, &r, out);
}

KilnResult KILN_CALL t_query(KilnEntity target, const KilnKnowledgeQuery* q, uint32_t mode, uint8_t* out) {
    if (!q || !out || mode > KILN_KNOW_MODE_PERSONAL) return KILN_ERR_INVALID_ARGUMENT;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!g_journal_ok || !g_world_ok || !g_w.g38) return KILN_ERR_UNAVAILABLE;
    if (q->id == 0 || q->compare > KILN_KNOW_CMP_EQUALS || q->type > KILN_KNOW_Q_FLAG) return KILN_ERR_INVALID_ARGUMENT;
    if (target && !player_block(g_w.reg, target)) return KILN_ERR_UNAVAILABLE;
    if (q->type == KILN_KNOW_Q_EXTERN) {
        const CatQuery* cq = catalog_query_by_id(q->id);
        if (!cq) return catalog_ready() ? KILN_ERR_NOT_FOUND : KILN_ERR_UNAVAILABLE;
        if (!target && cq->player) return KILN_ERR_INVALID_ARGUMENT;  // a player query needs a player
    } else if (!(target ? (player_object(q->id) != nullptr || (!q->player_only && world_object(q->id) != nullptr))
                         : world_object(q->id) != nullptr)) {
        return KILN_ERR_NOT_FOUND;
    }
    uint8_t r = 0;
    const int err = g_query_eval(reinterpret_cast<void*>(g_w.g38), q, target, target ? mode : 0u, &r);
    if (err == 0x100) {
        KW("the game's query evaluator faulted (query 0x%08x type %u, target %u)", q->id, q->type, target);
        return KILN_ERR_INTERNAL;
    }
    if (err == 0x1f) return KILN_ERR_NOT_FOUND;
    if (err) return KILN_ERR_UNAVAILABLE;
    *out = r ? 1 : 0;
    return KILN_OK;
}

KilnResult KILN_CALL t_resolve(KilnStr name, KilnKnowledgeName* out) {
    if (!out || !name.ptr) return KILN_ERR_INVALID_ARGUMENT;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    std::string s(name.ptr, name.len);
    while (!s.empty() && std::isspace(static_cast<unsigned char>(s.back()))) s.pop_back();
    while (!s.empty() && std::isspace(static_cast<unsigned char>(s.front()))) s.erase(s.begin());
    KilnKnowledgeName n{};
    n.size = sizeof n;
    uint32_t id = 0;
    bool ok = false;
    if (parse_raw_id(s, &id)) {
        n.kind = KILN_KNOW_NAME_KNOWLEDGE;
        n.id = id;
        n.query = KilnKnowledgeQuery{id, 1, KILN_KNOW_CMP_EQUALS, KILN_KNOW_Q_BOOL, 0, 0};
        ok = true;
    } else {
        const std::string l = lower(s);
        if (l.starts_with("line:")) {
            if (catalog_resolve_line(s, &id)) {
                n.kind = KILN_KNOW_NAME_KNOWLEDGE;
                n.id = id;
                n.query = KilnKnowledgeQuery{id, 1, KILN_KNOW_CMP_EQUALS, KILN_KNOW_Q_BOOL, 0, 0};
                ok = true;
            }
        } else if (native_pack_resolve(l, &id)) {  // a mod's own object: "<mod>:<name>"
            n.kind = KILN_KNOW_NAME_KNOWLEDGE;
            n.id = id;
            n.query = KilnKnowledgeQuery{id, 1, KILN_KNOW_CMP_EQUALS, KILN_KNOW_Q_BOOL, 0, 0};
            ok = true;
        } else {
            ok = catalog_resolve(l, &n);
        }
    }
    if (!ok) return catalog_ready() ? KILN_ERR_NOT_FOUND : KILN_ERR_UNAVAILABLE;
    const uint32_t size = out->size ? std::min<uint32_t>(out->size, sizeof n) : sizeof n;
    std::memcpy(out, &n, size);
    out->size = size;
    return KILN_OK;
}

KilnResult copy_name(const std::string& s, char* buf, size_t cap, size_t* len) {
    if (len) *len = s.size();
    if (buf && cap) {
        const size_t n = std::min(s.size(), cap - 1);
        std::memcpy(buf, s.data(), n);
        buf[n] = 0;
    }
    return buf && cap && s.size() >= cap ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}

KilnResult KILN_CALL t_name_of(uint32_t id, uint32_t kind, char* buf, size_t cap, size_t* len) {
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!catalog_ready()) return KILN_ERR_UNAVAILABLE;
    const std::string s = catalog_name_of(id, kind);
    copy_name(s, buf, cap, len);
    return s.empty() ? KILN_ERR_NOT_FOUND : KILN_OK;
}

uint32_t KILN_CALL t_catalog_count(uint32_t cat) { return catalog_count(cat); }

KilnResult KILN_CALL t_catalog_at(uint32_t cat, uint32_t index, KilnKnowledgeName* out, char* buf, size_t cap, size_t* len) {
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!catalog_ready()) return KILN_ERR_UNAVAILABLE;
    if (index >= catalog_count(cat)) return KILN_ERR_NOT_FOUND;
    const std::string name = catalog_entry_name(cat, index);
    if (out) {
        KilnKnowledgeName n{};
        n.size = sizeof n;
        catalog_resolve(lower(name), &n);
        const uint32_t size = out->size ? std::min<uint32_t>(out->size, sizeof n) : sizeof n;
        std::memcpy(out, &n, size);
        out->size = size;
    }
    return copy_name(name, buf, cap, len);
}

KilnResult KILN_CALL t_journal_quest(uint32_t index, KilnJournalQuest* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!catalog_ready()) return KILN_ERR_UNAVAILABLE;
    const CatQuest* q = catalog_quest(index);
    if (!q) return KILN_ERR_NOT_FOUND;
    const uint32_t size = out->size ? std::min<uint32_t>(out->size, sizeof q->quest) : sizeof q->quest;
    std::memcpy(out, &q->quest, size);
    out->size = size;
    return KILN_OK;
}

KilnResult KILN_CALL t_journal_step(uint32_t quest, uint32_t step, KilnJournalStep* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!catalog_ready()) return KILN_ERR_UNAVAILABLE;
    const CatQuest* q = catalog_quest(quest);
    if (!q || step >= q->steps.size()) return KILN_ERR_NOT_FOUND;
    const uint32_t size = out->size ? std::min<uint32_t>(out->size, sizeof(KilnJournalStep)) : sizeof(KilnJournalStep);
    std::memcpy(out, &q->steps[step], size);
    out->size = size;
    return KILN_OK;
}

KilnResult KILN_CALL t_npc(uint32_t index, KilnKnowledgeNpc* out, char* buf, size_t cap, size_t* len) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!catalog_ready()) return KILN_ERR_UNAVAILABLE;
    const CatNpc* n = catalog_npc(index);
    if (!n) return KILN_ERR_NOT_FOUND;
    KilnKnowledgeNpc v = n->npc;
    v.unlocked = 0xff;
    uint64_t pages[2] = {};
    uint32_t npages = 0, count = 0;
    uint16_t ver = 0;
    // through the roster's pages (roster.cpp): an entry past the pages this registry has stays unknown (0xff)
    if (g_npc_ok && npc_unlock_pages_server(pages, &npages, &ver, &count) && index < npages * 64u && index < count)
        v.unlocked = (pages[index / 64] >> (index % 64)) & 1;
    const uint32_t size = out->size ? std::min<uint32_t>(out->size, sizeof v) : sizeof v;
    std::memcpy(out, &v, size);
    out->size = size;
    return copy_name(n->name, buf, cap, len);
}

KilnResult KILN_CALL t_npc_workshop_label(uint32_t index, uint32_t* out_label) {
    if (!out_label) return KILN_ERR_INVALID_ARGUMENT;
    *out_label = 0;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!catalog_ready()) return KILN_ERR_UNAVAILABLE;
    const CatNpc* n = catalog_npc(index);
    if (!n) return KILN_ERR_NOT_FOUND;
    *out_label = n->workshop_label;
    return KILN_OK;
}

KilnResult KILN_CALL t_events(uint64_t after, KilnKnowledgeEvent* out, uint32_t cap, uint32_t* count) {
    if (!count || (cap && !out)) return KILN_ERR_INVALID_ARGUMENT;
    g_events_observed.store(true, std::memory_order_release);
    std::lock_guard lock(g_mu);
    const uint64_t last = g_seq.load();
    uint64_t first = after + 1;
    if (last >= kRing && first <= last - kRing) {
        const uint64_t oldest = last - kRing + 1;
        if (cap) KW("%llu knowledge events were not retained for the reader (the %zu-event ring overflowed; withheld XP events may be among them)",
                    static_cast<unsigned long long>(oldest - first), kRing);
        first = oldest;
    }
    uint32_t n = 0;
    for (uint64_t s = first; s <= last && n < cap; ++s) out[n++] = g_ring[s % kRing];
    *count = n;
    return KILN_OK;
}

uint64_t KILN_CALL t_last_seq() {
    g_events_observed.store(true, std::memory_order_release);
    return g_seq.load();
}

KilnResult KILN_CALL t_held_ops(uint64_t held, KilnKnowledgeOp* out, uint32_t cap, uint32_t* count) {
    if (!count || (cap && !out)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mu);
    for (const Held& h : g_held)
        if (h.id == held) {
            const uint32_t n = static_cast<uint32_t>(h.ops.size());
            for (uint32_t i = 0; i < n && i < cap; ++i) out[i] = h.ops[i];
            *count = n;
            return n > cap ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
        }
    return KILN_ERR_NOT_FOUND;
}

KilnResult KILN_CALL t_decide(uint64_t held, int32_t decision) {
    if (decision < KILN_KNOW_DEFAULT || decision > KILN_KNOW_ALLOW) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mu);
    for (Held& h : g_held)
        if (h.id == held) {
            h.decision = decision;
            h.due = true;
            return KILN_OK;
        }
    return KILN_ERR_NOT_FOUND;
}

KilnResult KILN_CALL t_listen(uint32_t kinds) {
    if (kinds & ~(KILN_KNOW_LISTEN_CLIENT | KILN_KNOW_LISTEN_DIALOGUE)) return KILN_ERR_INVALID_ARGUMENT;
    if (kinds != 0) g_events_observed.store(true, std::memory_order_release);
    g_listen = kinds;
    return KILN_OK;
}

KilnResult KILN_CALL t_settings(KilnKnowledgeSettings* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    KilnKnowledgeSettings s{};
    s.size = sizeof s;
    {
        std::lock_guard lock(g_mu);
        s.veto_client = g_set.veto_client;
        s.check_dialogue = g_set.check_dialogue;
        s.log_client = g_set.log_client;
        s.dialogue_range = g_set.dialogue_range;
        s.allow_count = static_cast<uint32_t>(g_allow.size());
    }
    const uint32_t size = out->size ? std::min<uint32_t>(out->size, sizeof s) : sizeof s;
    std::memcpy(out, &s, size);
    out->size = size;
    return KILN_OK;
}

KilnResult KILN_CALL t_configure(const KilnKnowledgeSettings* in) {
    if (!in || in->size < sizeof(KilnKnowledgeSettings) || !(in->dialogue_range >= 0.f && in->dialogue_range < 1e6f))
        return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mu);
    g_set.veto_client = in->veto_client != 0;
    g_set.check_dialogue = in->check_dialogue != 0;
    g_set.log_client = in->log_client != 0;
    g_set.dialogue_range = in->dialogue_range;
    update_flags_locked();
    KI("settings (configure): vetoClientKnowledge %s, checkDialogue %s (range %.1f m)", g_set.veto_client ? "ON" : "off",
       g_set.check_dialogue ? "ON" : "off", g_set.dialogue_range);
    return KILN_OK;
}

KilnResult KILN_CALL t_allow(const uint32_t* ids, uint32_t count) {
    if (count && !ids) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mu);
    g_allow_runtime.assign(ids, ids + count);
    rebuild_allow_locked();
    return KILN_OK;
}

KilnResult KILN_CALL t_native_manifest(char* buffer, size_t capacity, size_t* out_len) {
    const std::string m = native_pack_manifest();
    if (out_len) *out_len = m.size();
    if (!buffer || capacity <= m.size()) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(buffer, m.data(), m.size());
    buffer[m.size()] = 0;
    return KILN_OK;
}

// Lab only: a character's record arriving on a free block (kiln_knowledge.h). Offsets: 0x99f3d0 (activate), 0x9a1110 (load).
KilnResult KILN_CALL t_lab_record(KilnEntity target, uint32_t phase, const uint32_t* ids, const uint32_t* values, uint32_t count) {
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!g_changes_ok || L.block_dirty != L.block_valid + 2) return KILN_ERR_UNAVAILABLE;
    if (target == 0 || target > 64 || (count && (!ids || !values))) return KILN_ERR_INVALID_ARGUMENT;
    const uintptr_t reg = g_w.reg;
    const uintptr_t b = reg ? player_block(reg, target, false) : 0;
    if (!b) return KILN_ERR_NOT_FOUND;
    const uint64_t bit = 1ull << (target - 1);
    uint8_t valid = 0;
    if (!rd(b + L.block_valid, &valid)) return KILN_ERR_INTERNAL;
    switch (phase) {
    case 0: {
        if (valid) return KILN_ERR_INVALID_ARGUMENT;
        g_lab_blocks |= bit;
        const bool ok = wr(b + L.block_version, static_cast<uint16_t>(0)) && wr(b + L.block_valid + 1, static_cast<uint16_t>(0x100)) &&
                        wr(b + L.block_valid, static_cast<uint8_t>(1));
        return ok ? KILN_OK : KILN_ERR_INTERNAL;
    }
    case 1: {
        if (!(g_lab_blocks & bit) || !valid) return KILN_ERR_INVALID_ARGUMENT;
        for (uint32_t i = 0; i < count; ++i)
            if (!g_store(reinterpret_cast<void*>(b), ids[i], (0xffull << 32) | values[i])) return KILN_ERR_INTERNAL;
        return wr(b + L.block_valid + 1, static_cast<uint16_t>(0x101)) ? KILN_OK : KILN_ERR_INTERNAL;
    }
    case 2:
        if (!(g_lab_blocks & bit)) return KILN_ERR_INVALID_ARGUMENT;
        g_lab_blocks &= ~bit;
        return wr(b + L.block_valid, static_cast<uint8_t>(0)) ? KILN_OK : KILN_ERR_INTERNAL;
    default:
        return KILN_ERR_INVALID_ARGUMENT;
    }
}

// ------------------------------------------------------------------------------------------- shared progression -
// The static map of a kind: {buckets, keys, values} BlobArrays (keys: the ids in entry order). False before a world's
// GameKnowledgeResource is found or without quests.objects.
bool static_keys(uint32_t kind, uintptr_t* base, uint32_t* count) {
    if (!g_know_ok || !g_objects_ok || (kind != KILN_KNOW_OBJECTS_WORLD && kind != KILN_KNOW_OBJECTS_PLAYER)) return false;
    const uintptr_t res = g_res_any.load(std::memory_order_acquire);
    if (!res) return false;
    const uintptr_t map = kind == KILN_KNOW_OBJECTS_WORLD ? res : res + L.data_player_map;
    return blob(map + L.static_keys, base, count) && (*count == 0 || *base) && *count < (1u << 20);
}

uint32_t KILN_CALL t_object_count(uint32_t kind) {
    uintptr_t base = 0;
    uint32_t n = 0;
    return static_keys(kind, &base, &n) ? n : 0;
}

KilnResult KILN_CALL t_object_at(uint32_t kind, uint32_t index, KilnKnowledgeInfo* out) {
    if (!out || (kind != KILN_KNOW_OBJECTS_WORLD && kind != KILN_KNOW_OBJECTS_PLAYER)) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_know_ok || !g_objects_ok || !g_res_any.load()) return KILN_ERR_UNAVAILABLE;
    uintptr_t base = 0;
    uint32_t n = 0, id = 0;
    if (!static_keys(kind, &base, &n)) return KILN_ERR_INTERNAL;
    if (index >= n) return KILN_ERR_NOT_FOUND;
    if (!rd(base + static_cast<uintptr_t>(index) * sizeof(uint32_t), &id)) return KILN_ERR_INTERNAL;
    return fill_info(id, out);
}

std::string share_reason() {
    if (!g_know_ok) return "kiln.knowledge is off on this build (quests.knowledge)";
    std::string r;
    auto add = [&](const char* t) { r += r.empty() ? t : std::string("; ") + t; };
    if (!g_changes_ok) add("no in-step apply (quests.changes, or its detour is off): no grants without XP, no catch-ups, no guard");
    else if (g_xp_faulted) add("the pending XP list could not be validated or safely cut: XP suppression and the guard are off");
    else if (!g_xp_ok) add("feature quests.grant_no_xp is off on this build: grants keep their XP, no guard");
    else if (g_guard_hook_state.load() < 0) add("the detour on the per-player apply could not be installed: no guard");
    if (!share_owner_ready()) add("owner liveness or unload cleanup is unavailable: no catch-ups or experience guard");
    if (g_quest_state.load() == 0) add("quest rewards not guarded (quests.quest_rewards is off)");
    else if (g_quest_state.load() < 0) add("quest rewards not guarded (their hooks failed or faulted)");
    if (!g_objects_ok) add(g_objects_off);
    return r;
}

KilnResult KILN_CALL t_share_status(KilnKnowledgeShareStatus* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    KilnKnowledgeShareStatus s{};
    s.size = sizeof s;
    s.no_experience = g_changes_ok && g_xp_ok;
    s.objects = g_know_ok && g_objects_ok;
    s.catch_up = g_changes_ok && share_owner_ready();
    s.guard = guard_live() && share_owner_ready();
    s.world_objects = t_object_count(KILN_KNOW_OBJECTS_WORLD);
    s.player_objects = t_object_count(KILN_KNOW_OBJECTS_PLAYER);
    s.queue_limit = share::queue_limit(static_cast<uint32_t>(L.queue_cap));
    s.guarded_ids = g_guard_count.load();
    s.quest_guard = s.guard && quest_on();
    s.guard_ready = s.guard && (s.quest_guard || catalog_ready());  // experience_guard's NOT_READY test (kf-api-fixes)
    s.withheld_events = 1;  // this kiln.knowledge posts KILN_KNOW_EVENT_XP_WITHHELD (0.2.0-dev.32.17, kindred-api)
    s.quest_experience_withheld = g_quest_withheld.load();
    s.experience_dropped = g_xp_dropped.load();
    s.experience_withheld = g_xp_withheld.load();
    s.catch_up_grants = g_cu_grants.load();
    {
        std::lock_guard lock(g_cu_mu);
        s.catch_ups = g_book.live_count();
    }
    std::snprintf(s.reason, sizeof s.reason, "%s", share_reason().c_str());
    const uint32_t size = out->size ? std::min<uint32_t>(out->size, sizeof s) : sizeof s;
    std::memcpy(out, &s, size);
    out->size = size;
    return KILN_OK;
}

KilnResult KILN_CALL t_catchup_start(KilnOwner owner, const KilnKnowledgeCatchUpRequest* request, uint64_t* out_id) {
    if (const KilnResult rc = share::Book::check(request); rc != KILN_OK) return rc;
    if (!g_know_ok || !g_changes_ok || !g_res_any.load()) return KILN_ERR_UNAVAILABLE;
    if ((request->flags & KILN_KNOW_CATCHUP_NO_EXPERIENCE) && !g_xp_ok) return KILN_ERR_UNAVAILABLE;
    if (!share_owner_ready()) return KILN_ERR_UNAVAILABLE;
    uint64_t id = 0;
    {
        // Any thread: read the player's block under the lock world_reset takes after clearing g_reg_any, so the world
        // stop cannot return (and the game free the registry) mid-read, and a stopped world is never admitted to.
        std::lock_guard lock(g_cu_mu);
        const uintptr_t reg = g_reg_any.load();
        if (!reg || !player_block(reg, request->target)) return KILN_ERR_UNAVAILABLE;
        if (const KilnResult rc = share_owner_check(owner); rc != KILN_OK) return rc;
        if (const KilnResult rc = g_book.add(owner, request, g_step.load(), &id, session_of(request->target)); rc != KILN_OK) return rc;
        g_cu_live = g_book.live_count();
    }
    KI("catch-up %llu for player %u: %u ids%s%s, %u grants a step%s", static_cast<unsigned long long>(id), request->target,
       request->count, (request->flags & KILN_KNOW_CATCHUP_NO_EXPERIENCE) ? ", without XP" : "",
       (request->flags & KILN_KNOW_CATCHUP_NOW) ? ", not waiting for the record" : "",
       request->per_step ? request->per_step : share::kDefaultPerStep, request->queue_below ? " (lower queue limit)" : "");
    if (out_id) *out_id = id;
    return KILN_OK;
}

KilnResult KILN_CALL t_catchup_status(uint64_t id, KilnKnowledgeCatchUpStatus* out) {
    std::lock_guard lock(g_cu_mu);
    return g_book.status(id, out);
}

KilnResult KILN_CALL t_catchup_cancel(uint64_t id) {
    std::lock_guard lock(g_cu_mu);
    const KilnResult rc = g_book.cancel(id, g_step.load());
    if (rc == KILN_OK) KI("catch-up %llu cancelled", static_cast<unsigned long long>(id));
    return rc;
}

// The detour on the per-player apply, in at its first use (the experience guard's first set, or the Gate's question for the
// game's own grants): a server that needs neither has no hook there. Tick thread
bool apply_player_hook(const char* who) {
    if (g_guard_hook_state.load() == 0) {
        auto sub_a = gf::quests::knowledgeApplyPlayer::after(g_owner, &on_apply_player_after, 0, 0,
                                                             "quests/KnowledgeApplyPlayer");
        auto sub_b = sub_a.ok()
            ? gf::quests::knowledgeApplyPlayer::before(g_owner, &on_apply_player_before, 0, 0,
                                                       "quests/KnowledgeApplyPlayer")
            : gf::Subscription{};
        if (!sub_a.ok() || !sub_b.ok()) {
            sub_b.reset();
            sub_a.reset();
            g_guard_hook_state = -1;
            guard_off("its detour did not install");  // none can be held yet (the first set installs it): kept uniform
            set_reason("detour on the per-player knowledge apply failed: no experience guard");
            report_share_rows();
            return false;
        }
        (void)sub_a.detach();
        (void)sub_b.detach();
        g_guard_hook_state = 1;
        KI("%s: detour on the per-player knowledge apply installed (first use)", who);
    }
    return g_guard_hook_state.load() > 0;
}

// ---- kiln.internal.knowledge: the Gate's playerState binder (kiln-players.dll) ----
uint32_t KILN_CALL in_record_arrived(KilnEntity player) {
    const uintptr_t reg = g_reg_any.load();
    uint8_t single = 0;
    if (!reg || !player || player > g_rec_seen.size() || !rd(reg + L.single, &single)) return 0;
    const uint32_t i = single ? 0 : player - 1;  // a single-player registry has every player in block 0
    const uint64_t whose = g_rec_session[i].load(std::memory_order_relaxed);
    // whose 0: it came before kiln.players had the player in game, so it is this one's (a leave clears the mark)
    return g_rec_seen[i].load(std::memory_order_acquire) && (single || !whose || whose == session_of(player)) ? 1u : 0u;
}
KilnResult KILN_CALL in_tell_game_grants(uint32_t on) {
    if (!on) return g_tell_game.store(false, std::memory_order_release), KILN_OK;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!g_know_ok || !g_changes_ok || !gf::quests::knowledgeApplyPlayer::is_resolved() || !apply_player_hook("playerState")) return KILN_ERR_UNAVAILABLE;
    g_tell_game.store(true, std::memory_order_release);
    return KILN_OK;
}
const KilnKnowledgeInternalApi kInternal = {
    {sizeof(KilnKnowledgeInternalApi), KILN_KNOWLEDGE_INTERNAL_VERSION}, &in_record_arrived, &in_tell_game_grants};

// experience_guard and experience_guard_ex: why = which refusal an UNAVAILABLE is (KILN_KNOW_GUARD_*; OK otherwise).
KilnResult experience_guard_set(KilnOwner owner, KilnEntity player, const uint32_t* ids, uint32_t count, uint32_t& why) {
    why = KILN_KNOW_GUARD_OK;
    auto refuse = [&why](uint32_t w) -> KilnResult {
        why = w;
        return KILN_ERR_UNAVAILABLE;
    };
    if (player == 0 || player > 64 || count > share::kMaxEntries || (count && !ids)) return KILN_ERR_INVALID_ARGUMENT;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    const std::pair<KilnOwner, KilnEntity> key{owner, player};
    if (!count) {
        // A release is always accepted, also once the guard is off (a fault dropped the ids already) and from an owner
        // that is retiring (its ids went with it): it can only take ids out, so a mod can always clear its guard.
        std::lock_guard lock(g_guard_mu);
        if (g_guard_sets.erase(key)) guard_rebuild_locked(player - 1);
        return KILN_OK;
    }
    if (!guard_live() || !share_owner_ready()) return refuse(KILN_KNOW_GUARD_OFF);
    const uintptr_t reg = g_reg_any.load();
    if (!reg || !player_block(reg, player)) return refuse(KILN_KNOW_GUARD_NOT_IN_GAME);
    // Quest rewards are paid outside the per-player apply (kf-quest-xp): without their hooks a guarded quest would still
    // pay, so ids that are a quest's rewarded mark are refused then, and every id while the journal is not read yet (not
    // ready: share_status.guard_ready turns 1 once it is, a world's first steps; kf-api-fixes).
    // The catalog names a quest's own entry id "quest:<id>"; its steps' ids ("quest:<id>.step<n>.done") are no reward.
    if (!quest_on()) {
        if (!catalog_ready()) {
            KI("experience guard not ready for player %u: quest-reward XP cannot be withheld on this build, so the ids are "
               "checked against the journal, which is not read yet; nothing changed", player);
            return refuse(KILN_KNOW_GUARD_NOT_READY);
        }
        auto quest_mark = [](uint32_t id) {
            const std::string n = catalog_name_of(id, KILN_KNOW_NAME_KNOWLEDGE);
            return n.rfind("quest:", 0) == 0 && n.find('.') == std::string::npos;
        };
        for (uint32_t i = 0; i < count; ++i)
            if (quest_mark(ids[i])) {
                KW("experience guard refused for player %u: id 0x%08x is a quest's rewarded mark, and quest-reward XP cannot "
                   "be withheld on this build (quests.quest_reward_guard)", player, ids[i]);
                return refuse(KILN_KNOW_GUARD_QUEST_REWARD);
            }
    }
    if (!apply_player_hook("experience guard")) return refuse(KILN_KNOW_GUARD_OFF);
    std::lock_guard lock(g_guard_mu);
    if (const KilnResult rc = share_owner_check(owner); rc != KILN_OK)
        return rc == KILN_ERR_UNAVAILABLE ? refuse(KILN_KNOW_GUARD_OFF) : rc;
    if (!guard_live()) return refuse(KILN_KNOW_GUARD_OFF);  // a fault since the check above: its guard_off ran or waits for us
    std::vector<uint32_t> v(ids, ids + count);
    std::sort(v.begin(), v.end());
    v.erase(std::unique(v.begin(), v.end()), v.end());
    g_guard_sets[key] = std::move(v);
    guard_rebuild_locked(player - 1);
    return KILN_OK;
}

KilnResult KILN_CALL t_experience_guard(KilnOwner owner, KilnEntity player, const uint32_t* ids, uint32_t count) {
    uint32_t why = KILN_KNOW_GUARD_OK;
    return experience_guard_set(owner, player, ids, count, why);
}

// since 0.2.0-dev.32.14 (kf-api-fixes): the same, and which refusal an UNAVAILABLE was
KilnResult KILN_CALL t_experience_guard_ex(KilnOwner owner, KilnEntity player, const uint32_t* ids, uint32_t count,
                                           uint32_t* out_refusal) {
    uint32_t why = KILN_KNOW_GUARD_OK;
    const KilnResult rc = experience_guard_set(owner, player, ids, count, why);
    if (out_refusal) *out_refusal = rc == KILN_ERR_UNAVAILABLE ? why : KILN_KNOW_GUARD_OK;
    return rc;
}

// since 1.0 (the do/get audit, KnowledgeScope.WithheldExperience): the owner's ids for one player as the guard holds them
// now. experience_guard_set keeps each list sorted and distinct, and every path that drops ids (a release, guard_player_left
// at a leave and at the world's stop, guard_off at a fault, share_owner_retiring) erases the (owner, player) list, so the
// list is the answer. Any thread: g_guard_mu.
KilnResult KILN_CALL t_experience_guard_get(KilnOwner owner, KilnEntity player, uint32_t* out, uint32_t cap,
                                            uint32_t* count) {
    if (!count) return KILN_ERR_INVALID_ARGUMENT;
    *count = 0;
    if (player == 0 || player > 64 || (cap && !out)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_guard_mu);
    const auto it = g_guard_sets.find({owner, player});
    if (it == g_guard_sets.end()) return KILN_OK;
    const auto n = static_cast<uint32_t>(it->second.size());
    *count = n;
    const uint32_t copy = n < cap ? n : cap;
    if (copy) std::memcpy(out, it->second.data(), copy * sizeof(uint32_t));
    return copy < n ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}

// The native rows of shared progression (sigdb/capabilities/quests.json): quests.catch_up and quests.experience_guard.
void report_share_rows() {
    static const KilnCapsApi* c = static_cast<const KilnCapsApi*>(g_api->service(kstr(KILN_CAPS_SERVICE), 1));
    if (!c || !c->report) return;
    auto row = [&](const char* name, bool on, uint32_t reason, const std::string& text) {
        c->report(g_owner, kstr(name), on ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE, on ? KILN_CAP_REASON_NONE : reason,
                  KilnStr{text.data(), text.size()});
    };
    const std::string why = "kiln.knowledge: " + share_reason();
    if (g_xp_faulted) row("quests.grant_no_xp", false, KILN_CAP_REASON_FAULTED, why);
    // off since the load (a part did not resolve) or later (the in-step apply or the guard's detour faulted)
    const bool faulted = g_know_ok && g_changes_loaded && !g_changes_ok;
    row("quests.catch_up", g_changes_ok && share_owner_ready(), faulted ? KILN_CAP_REASON_FAULTED : KILN_CAP_REASON_SYMBOL_MISSING, why);
    const bool guard = guard_live() && share_owner_ready();
    row("quests.experience_guard", guard,
        faulted || g_xp_faulted || g_guard_hook_state.load() < 0 ? KILN_CAP_REASON_FAULTED : KILN_CAP_REASON_SYMBOL_MISSING, why);
    // kf-quest-xp: the guard also covers trigger_quest_rewards' XP (its hooks are in and have not faulted)
    row("quests.quest_reward_guard", guard && quest_on(),
        !guard ? (faulted || g_xp_faulted || g_guard_hook_state.load() < 0 ? KILN_CAP_REASON_FAULTED : KILN_CAP_REASON_SYMBOL_MISSING)
               : g_quest_state.load() < 0 ? KILN_CAP_REASON_FAULTED : KILN_CAP_REASON_SYMBOL_MISSING,
        why);
}

// local_watch with the owner checks of the other owner-bound calls: a revoked owner is refused, and the retiring
// observer (share_owner_retiring, which ends an owner's watches) is subscribed before the first watch is admitted.
KilnResult KILN_CALL t_local_watch(KilnOwner owner, const KilnKnowledgeQuery* queries, uint32_t count, uint32_t mode,
                                   uint64_t* out_id) {
    if (out_id) *out_id = 0;
    try {
        // The book can repeat this check under its lock if it could not remember a retirement.
        // UNAVAILABLE from the owner registry is a tracking failure, not a fault of the journal.
        const auto check_owner = [](KilnOwner id) -> KilnResult {
            const auto rc = share_owner_check(id);
            if (rc == KILN_OK || rc == KILN_ERR_REVOKED) return rc;
            return KILN_ERR_INTERNAL;
        };
        if (owner) {
            if (const auto rc = check_owner(owner); rc != KILN_OK) return rc;
        }
        return local_watch(owner, queries, count, mode, out_id, check_owner);
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

const KilnKnowledgeApi kTable = {
    {sizeof(KilnKnowledgeApi), KILN_KNOWLEDGE_VERSION},
    &t_status, &t_info, &t_get, &t_list, &t_submit, &t_result, &t_grant, &t_revoke, &t_query, &t_resolve, &t_name_of,
    &t_catalog_count, &t_catalog_at, &t_journal_quest, &t_journal_step, &t_npc, &t_events, &t_last_seq, &t_held_ops,
    &t_decide, &t_listen, &t_settings, &t_configure, &t_allow, &t_native_manifest, &t_lab_record,
    &flame_status, &flame_set, &flame_result,
    &roster_world, &roster_budget, &npc_unlock_at,  // since 0.2.0-dev.29
    &t_share_status, &t_object_count, &t_object_at, &t_catchup_start, &t_catchup_status, &t_catchup_cancel,
    &t_experience_guard,  // since 0.2.0-dev.32.13
    &t_list_states, &t_experience_guard_ex,  // since 0.2.0-dev.32.14
    &t_local_watch, &local_read, &local_unwatch,  // since 0.2.0-dev.33.17
    &t_experience_guard_get,  // since 1.0
    &t_npc_workshop_label,    // since 1.0
    &local_npc_dialogue_summary, &local_npc_dialogue_read,  // since 1.0 (kiln#435)
};
static_assert(offsetof(KilnKnowledgeApi, flame_result) == 232 && offsetof(KilnKnowledgeApi, roster_world) == 240 &&
                  offsetof(KilnKnowledgeApi, roster_budget) == 248 && offsetof(KilnKnowledgeApi, npc_unlock_at) == 256,
              "kiln.knowledge appends roster_world, roster_budget, npc_unlock_at at 240 (0.2.0-dev.29)");
static_assert(sizeof(KilnKnowledgeApi) >= 320 && offsetof(KilnKnowledgeApi, share_status) == 264 &&
                  offsetof(KilnKnowledgeApi, object_count) == 272 && offsetof(KilnKnowledgeApi, object_at) == 280 &&
                  offsetof(KilnKnowledgeApi, catchup_start) == 288 && offsetof(KilnKnowledgeApi, catchup_status) == 296 &&
                  offsetof(KilnKnowledgeApi, catchup_cancel) == 304 && offsetof(KilnKnowledgeApi, experience_guard) == 312,
              "kiln.knowledge appends shared progression at 264 (0.2.0-dev.32.13)");
static_assert(sizeof(KilnKnowledgeApi) >= 336 && offsetof(KilnKnowledgeApi, list_states) == 320 &&
                  offsetof(KilnKnowledgeApi, experience_guard_ex) == 328 && sizeof(KilnKnowledgeListState) == 12 &&
                  offsetof(KilnKnowledgeListState, new_mask) == 10,
              "kiln.knowledge appends list_states at 320 and experience_guard_ex at 328 (0.2.0-dev.32.14)");
static_assert(sizeof(KilnKnowledgeApi) >= 360 && offsetof(KilnKnowledgeApi, local_watch) == 336 &&
                  offsetof(KilnKnowledgeApi, local_read) == 344 && offsetof(KilnKnowledgeApi, local_unwatch) == 352 &&
                  sizeof(KilnKnowledgeLocalInfo) == 40 && offsetof(KilnKnowledgeLocalInfo, revision) == 24 &&
                  offsetof(KilnKnowledgeLocalInfo, passes) == 32,
              "kiln.knowledge appends the joined-client journal at 336 (0.2.0-dev.33.17)");
static_assert(sizeof(KilnKnowledgeApi) == 392 && offsetof(KilnKnowledgeApi, experience_guard_get) == 360 &&
                  offsetof(KilnKnowledgeApi, npc_workshop_label) == 368 &&
                  offsetof(KilnKnowledgeApi, local_npc_dialogue_summary) == 376 &&
                  offsetof(KilnKnowledgeApi, local_npc_dialogue_read) == 384 &&
                  sizeof(KilnNpcDialogueOption) == 16 && sizeof(KilnNpcDialogueInfo) == 48 &&
                  sizeof(KilnNpcDialogueSummary) == 32,
              "kiln.knowledge appends experience_guard_get at 360, npc_workshop_label at 368 and local_npc_dialogue at 376 (1.0)");
static_assert(sizeof(KilnNpcUnlockReply) == 40 && offsetof(KilnNpcUnlockReply, revision) == 32, "KilnNpcUnlockReply layout");

// ------------------------------------------------------------------------------------------- setup ------------
bool cst(const char* name, int64_t* out) { return g_api->constant(kstr(name), out) == KILN_OK; }
bool feat(const char* name) { return g_api->feature(kstr(name)); }

bool load_layout() {
    // the BlobArray count's offset (no feature's input; its readers check it): a u32 after the i32 offset, at most a u64
    // further
    int64_t blob_count = -1;
    g_blob_count = 0;
    if (cst("quests/blob.count", &blob_count) && blob_count >= static_cast<int64_t>(sizeof(uint32_t)) &&
        blob_count <= static_cast<int64_t>(sizeof(uint64_t)))
        g_blob_count = static_cast<uint32_t>(blob_count);
    const bool world_find_ok = gf::quests::staticWorldFind::is_resolved();
    const bool player_find_ok = gf::quests::staticPlayerFind::is_resolved();
    bool know = feat("quests.knowledge") && gf::players::knowledgeIndex::is_resolved() &&
                gf::players::knowledgePlayerContext::is_resolved() && gf::players::knowledgeQueuePush::is_resolved() &&
                world_find_ok && player_find_ok &&
                cst("players/know.system", &L.system) && cst("players/know.single", &L.single) &&
                cst("quests/reg.data", &L.reg_data) && cst("quests/data.resource", &L.data_resource) &&
                cst("quests/data.player_map", &L.data_player_map) && cst("quests/static.type", &L.static_type) &&
                cst("quests/static.expected_flags", &L.static_flags) && cst("quests/reg.world_map", &L.world_map) &&
                cst("quests/reg.world_cap", &L.world_cap) && cst("quests/reg.world_values", &L.world_values) &&
                cst("quests/reg.world_bits", &L.world_bits) && cst("quests/reg.world_count", &L.world_count) &&
                cst("quests/reg.world_keys", &L.world_keys) && cst("quests/reg.world_version", &L.world_version) &&
                cst("quests/reg.blocks", &L.blocks) && cst("quests/block.valid", &L.block_valid) &&
                cst("quests/block.cap", &L.block_cap) && cst("quests/block.values", &L.block_values) &&
                cst("quests/block.bits", &L.block_bits) && cst("quests/block.count", &L.block_count) &&
                cst("quests/block.keys", &L.block_keys) && cst("quests/block.version", &L.block_version) &&
                cst("quests/block.stride", &L.stride) && cst("quests/queue.count", &L.queue_count) &&
                cst("quests/queue.capacity", &L.queue_cap);
    // the world map must have the player-block layout (KnowledgeIndex and the store are called on both)
    if (know && (L.world_cap - L.world_map != L.block_cap || L.world_values - L.world_map != L.block_values ||
                 L.world_bits - L.world_map != L.block_bits || L.world_keys - L.world_map != L.block_keys ||
                 L.world_count - L.world_map != L.block_count || L.stride < 0x60 || L.stride > 0x400)) {
        set_reason("the world map does not have the player-block layout on this build");
        know = false;
    }
    g_know_ok = know;
    g_world_find_ok = know && world_find_ok;
    g_player_find_ok = know && player_find_ok;
    if (!know) {
        set_reason("feature quests.knowledge is off on this build: kiln.knowledge unavailable");
        return false;
    }
    g_changes_ok = feat("quests.changes") && gf::quests::knowledgeApplyQueue::is_resolved() &&
                   gf::quests::knowledgeApplyOp::is_resolved() && gf::quests::changeListAppend::is_resolved() &&
                   gf::quests::blockStore::is_resolved() && cst("quests/reg.world_changes", &L.world_changes) &&
                   cst("quests/reg.world_dirty", &L.world_dirty) && cst("quests/block.changes", &L.block_changes) &&
                   cst("quests/block.dirty", &L.block_dirty) && cst("quests/list.count", &L.list_count) &&
                   cst("quests/list.entry", &L.list_entry) && L.list_entry == 16;
    if (!g_changes_ok) set_reason("feature quests.changes is off: no revoke/set, grants through the queue, no change events");
    // shared progression (0.2.0-dev.32.13): the pending XP list of the in-step apply, the per-player apply (the
    // experience guard's detour, installed at its first use) and the static maps' id lists
    g_xp_ok = g_changes_ok && feat("quests.grant_no_xp") && cst("quests/xp.list", &L.xp_list) &&
              cst("quests/xplist.count", &L.xplist_count) && cst("quests/xplist.capacity", &L.xplist_cap);
    g_apply_player_ok = g_xp_ok && gf::quests::knowledgeApplyPlayer::is_resolved();
    g_objects_ok = feat("quests.objects") && cst("quests/static_map.keys", &L.static_keys);
    g_objects_off = "feature quests.objects is off on this build: no object lists";
    if (g_objects_ok && !g_blob_count) {  // after the feature's own check: a feature sigdb holds keeps its reason
        g_objects_ok = false;
        g_objects_off = "the game's BlobArray layout (sigdb quests/blob.count) is not resolved on this build: no object lists";
        set_reason("%s", g_objects_off);
    }
    // quest rewards under the guard (kf-quest-xp): the list's entries must hold their amount
    if (feat("quests.quest_rewards") && gf::quests::questReward::is_resolved() &&
        gf::quests::questReward::tap_rewardPaid::is_resolved() && cst("quests/qreward.amount", &L.quest_amount) &&
        cst("quests/qreward.stride", &L.quest_stride) && L.quest_amount >= 1 && L.quest_stride >= L.quest_amount + 4 &&
        L.quest_stride <= 64)  // kiln-game-value: not a game value: Kiln's sanity bound on sigdb quests/qreward.stride
        g_quest_state = 2;    // resolved; install_hooks makes it 1
    else
        set_reason("feature quests.quest_rewards is off on this build: quest-reward XP cannot be withheld");
    g_journal_ok = feat("quests.journal") && gf::quests::queryEval::is_resolved();
    g_npc_ok = feat("quests.npc");
    g_dialogue_ok = feat("quests.dialogue") && gf::quests::dialogLineFound::tap_lineFound::is_resolved() &&
                    gf::world::currentEntityId::is_resolved() && cst("quests/npcdialog.resource", &L.npcdialog_resource);
    g_input_ok = feat("quests.client_input") && gf::quests::knowledgeInputPush::tap_inputPush::is_resolved() &&
                 cst("quests/input.knowledge", &L.input_knowledge);
    // the engine's events-in queue layout (captured by kiln.combat from trigger_knowledge_on_kill)
    if (!(cst("combat/evq.first", &L.evq_first) && cst("combat/evq.blocks", &L.evq_blocks) &&
          cst("combat/evq.count", &L.evq_count) && cst("combat/evq.next", &L.evq_next) &&
          cst("combat/evq.block_shift", &L.evq_shift) && L.evq_shift >= 8 && L.evq_shift <= 16)) {
        L.evq_count = -1;
        KW("the events-in queue layout (combat/evq.*) is not resolved: no dialogue events");
    }
    return true;
}

void install_hooks() {
    if (g_changes_ok) {
        auto sub_a = gf::quests::knowledgeApplyQueue::after(g_owner, &on_apply_queue_after, 0, 0,
                                                            "quests/KnowledgeApplyQueue");
        auto sub_b = sub_a.ok()
            ? gf::quests::knowledgeApplyQueue::before(g_owner, &on_apply_queue_before, 0, 0,
                                                      "quests/KnowledgeApplyQueue")
            : gf::Subscription{};
        if (!sub_a.ok() || !sub_b.ok()) {
            sub_b.reset();
            sub_a.reset();
            set_reason("detour on KnowledgeApplyQueue failed: no revoke/set");
            g_changes_ok = false;
        } else {
            (void)sub_a.detach();
            (void)sub_b.detach();
        }
        g_changes_loaded = g_changes_ok.load();
    }
    if (g_input_ok) {
        auto sub = gf::quests::knowledgeInputPush::tap_inputPush::observe(g_owner, &on_input_push, 0, 0,
                                                                          "quests/KnowledgeInputPush");
        if (!sub.ok()) {
            set_reason("mid hook on the client knowledge input failed: no client veto");
            g_input_ok = false;
        } else {
            (void)sub.detach();
        }
    }
    if (g_dialogue_ok) {
        auto sub = gf::quests::dialogLineFound::tap_lineFound::modify(g_owner, &on_dialog_line, 0, 0,
                                                                      "quests/DialogLineFound");
        if (!sub.ok()) {
            set_reason("mid hook on the dialogue-line knowledge failed: no dialogue hold");
            g_dialogue_ok = false;
        } else {
            (void)sub.detach();
        }
    }
    if (g_quest_state.load() == 2) {
        // the mid hook and after first: an in-flight call can never push TLS state without an installed after to clear it
        auto sub_paid = gf::quests::questReward::tap_rewardPaid::modify(g_owner, &on_quest_reward_paid, 0, 0,
                                                                        "quests/QuestRewardPaid");
        auto sub_a = sub_paid.ok()
            ? gf::quests::questReward::after(g_owner, &on_quest_reward_after, 0, 0, "quests/QuestReward")
            : gf::Subscription{};
        auto sub_b = sub_a.ok()
            ? gf::quests::questReward::before(g_owner, &on_quest_reward_before, 0, 0, "quests/QuestReward")
            : gf::Subscription{};
        if (!sub_paid.ok() || !sub_a.ok() || !sub_b.ok()) {
            sub_b.reset();
            sub_a.reset();
            sub_paid.reset();
            g_quest_state = 0;
            quest_fault("the hooks on trigger_quest_rewards' payment did not install");
        } else {
            (void)sub_paid.detach();
            (void)sub_a.detach();
            (void)sub_b.detach();
            g_quest_state = 1;
        }
    }
}

void KILN_CALL on_ready(void*) {
    if (!gf::bound()) gf::bind_from(g_api);
    ensure_layout();      // the game's quest layouts by name (kiln.types, sigdb): every service is loaded now
    roster_ready();       // the npcs.* rows
    report_share_rows();  // quests.catch_up, quests.experience_guard
    kiln::survivors::survivors_ready();  // kiln.survivors: services, the bed program, its rows
    native_pack_boot();   // a boot profile: the mods' quest files are prepared with the boot generation (chapter 08)
    native_pack_ready();
    flame_ready();        // Flame mods: another loader's, not moved
    if (!g_know_ok) return;
    register_program();
}

}  // namespace
}  // namespace kiln::knowledge

using namespace kiln::knowledge;

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* api, KilnOwner owner, KilnPluginInfo* info) {
    if (api->abi_version != KILN_ABI_VERSION || api->size < sizeof(KilnApi)) return KILN_ERR_UNAVAILABLE;
    g_api = api;
    g_owner = owner;
    g_stamps.init(api);
    kiln::gate::functions::bind_from(api);
    info->id = KilnStr{KILN_KNOWLEDGE_SERVICE, sizeof(KILN_KNOWLEDGE_SERVICE) - 1};
    info->version = KilnStr{"1", 1};
    info->on_ready = &on_ready;
    if (!load_layout()) return KILN_ERR_UNAVAILABLE;
    local_journal_main();  // the joined client's journal (0.2.0-dev.33.17): the client world's Post step
    local_npc_dialogue_main();  // read-only per-NPC dialogue snapshot on the client (1.0, kiln#435)
    install_hooks();
    start_stop_main();    // the state file of a start an earlier stop ended moves aside
    roster_main();        // before the build can ask for the roster's maximum
    summon_room_main();   // before the build can add roster NPCs (summon_room_wanted)
    directory_room_main();   // likewise (directory_room_wanted)
    native_pack_install();
    std::string dir = api_path(KILN_PATH_CONFIG);
    if (dir.empty()) {
        const std::string kiln = api_path(KILN_PATH_KILN);
        if (!kiln.empty()) dir = kiln + "\\config";
    }
    if (!dir.empty()) g_cfg_path = std::filesystem::path(std::u8string(dir.begin(), dir.end())) / "knowledge.json";
    read_settings_file(true);
    KilnHandle h = 0, post_h = 0;
    api->subscribe_world(owner, &on_world, nullptr, &h);
    if (api->subscribe_tick(owner, KILN_TICK_PRE, &on_pre, nullptr, &h) != KILN_OK ||
        api->subscribe_tick(owner, KILN_TICK_POST, &on_post, nullptr, &post_h) != KILN_OK) {
        KW("no tick on this build: kiln.knowledge unavailable");
        return KILN_ERR_UNAVAILABLE;
    }
    if (post_h && api->service) {
        const auto* tp = static_cast<const KilnTickPostInternalApi*>(
            api->service(KilnStr{KILN_TICK_POST_INTERNAL_SERVICE, sizeof(KILN_TICK_POST_INTERNAL_SERVICE) - 1},
                         KILN_TICK_POST_INTERNAL_VERSION));
        if (tp && tp->header.version >= KILN_TICK_POST_INTERNAL_VERSION &&
            tp->header.size >= sizeof(KilnTickPostInternalApi) && tp->set_gate) {
            tp->set_gate(post_h, &want_post, nullptr);
        }
    }
    KI("layout: knowledge on, in-step apply %s (revoke/set, ordered grants, change events), journal %s, NPC registry %s, "
       "dialogue %s, client input %s, grants without XP %s, object lists %s",
       g_changes_ok ? "on" : "OFF", g_journal_ok ? "on" : "OFF", g_npc_ok ? "on" : "OFF", g_dialogue_ok ? "on" : "OFF",
       g_input_ok ? "on" : "OFF", g_xp_ok ? "on" : "OFF", g_objects_ok ? "on" : "OFF");
    api->register_service(owner, KilnStr{KILN_KNOWLEDGE_INTERNAL_SERVICE, sizeof(KILN_KNOWLEDGE_INTERNAL_SERVICE) - 1}, &kInternal);
    const KilnResult rc = api->register_service(owner, KilnStr{KILN_KNOWLEDGE_SERVICE, sizeof(KILN_KNOWLEDGE_SERVICE) - 1}, &kTable);
    if (rc == KILN_OK) kiln::survivors::survivors_main(api, owner);  // kiln.survivors rides on kiln.knowledge
    return rc;
}
