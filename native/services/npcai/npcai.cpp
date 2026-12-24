// SPDX-License-Identifier: MIT
// gate: binder creatureState (relations: the Gate's entity row is one owner's row here; the old owners' rows, pairs and table keep their rule; taps: npcai.sightRange seenFrom)
// kiln.npcai: who fights whom. Contract: native/core/abi/services/kiln_npcai.h; evidence: docs/re/npc-internals.md 3.6;
// usage: docs/kiln/modding/npc-ai.md.
//
// The game answers "would a fight b" and "is b on a's side" in five leaf functions over keen::FactionType (sigdb
// server.d/npcai.json). Their pointer forms get the two entities' Faction components, so a creature's own relations
// (rows) and its SenseFilter (pairs) can be told apart from everybody else's: in Pre, when no job runs, the components
// of the entities that have any are mapped back to them in a table the hooks read. The hooks run on the game's job
// threads: they only read that table and the faction table, published as immutable snapshots or atomic bytes. No managed callback runs in a hook.
//
// Villager combat bodies (since 0.2.0-dev.31.33, docs/kiln/services/villager-bodies.md): in a start where kiln.content gave
// villagers a combat body (row villagers.combat.body), a villager with one (he has Health, which no vanilla villager has) is
// no one's hostile target unless his mod's order says he fights and may be attacked (kiln.combat.villagers: FIGHTING with
// TARGETABLE). That is the civilian default from the first scan after he appears (once a second); kiln.combat drops every
// hit on a civilian from his first step either way. The shield answers the pointer form of Hostile only (the enemies'
// target gather and sensors); friendship and the faction table stay the game's.
//
// Sheltered players (0.2.0-dev.32.1, kiln.combat.shelter: Combat.Shelter): the same shield for a player kiln.combat
// shelters, read from its list() in every Pre, so enemies' target gather and alarm events skip them; kiln.combat drops
// their hits and clears what an enemy already had. Hostile is never true for two of the players' side in the game, so
// the shield changes nothing between players, pets and allies.
//
// How far a foe sees one entity (0.2.0-dev.33.28, FoeSight): enemy_combat_targets works out, for each foe and each candidate
// near it, from how far that foe sees that candidate, all of the game's own factors in. One tap there multiplies the
// finished number by what mods set for the candidate, unless the foe is alarmed about it already (sight.h; docs/re/npc-internals.md 3.8).
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <array>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <map>
#include <memory>
#include <cmath>
#include <mutex>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include "game_functions/npcai.g.h"
#include "game_functions/spawn.g.h"
#include "../decisions/world_gate.h"
#include "kiln_api.h"
#include "services/kiln_caps.h"
#include "services/kiln_combat_shelter.h"
#include "services/kiln_npcai.h"
#include "services/kiln_villager_guard.h"
#include "services/kiln_world.h"
#include "sight.h"

namespace {

namespace gf = kiln::gate::functions;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnWorldApi* g_world = nullptr;
uint32_t g_faction_hash = 0;

void logf(int level, const char* fmt, ...) {
    char buf[512];
    va_list ap;
    va_start(ap, fmt);
    int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (n < 0) return;
    if (n >= static_cast<int>(sizeof buf)) n = sizeof buf - 1;
    std::string line = "npcai: ";
    line.append(buf, static_cast<size_t>(n));
    g_api->log(g_owner, level, KilnStr{line.data(), line.size()});
}
#define NA_I(...) logf(KILN_LOG_INFO, __VA_ARGS__)
#define NA_W(...) logf(KILN_LOG_WARN, __VA_ARGS__)

bool on_tick() { return g_api->on_tick_thread && g_api->on_tick_thread(); }
bool server_world_ok() { return g_api->server_world && g_api->server_world() != 0; }

// ------------------------------------------------------------------------------------------------ state (tick) ----

std::mutex g_owner_mu;
std::map<std::string, uint32_t> g_owner_ids;
uint32_t g_next_owner = 1;

struct Cell {
    uint8_t rel;
    uint64_t seq;
};
uint64_t g_seq = 1;
// owner -> (a << 8 | b) -> what it set
std::map<uint32_t, std::map<uint16_t, Cell>> g_cells;
// the effective table: what the hooks read (bytes, written on the tick, read anywhere)
std::atomic<uint8_t> g_table[256 * 256]{};
std::atomic<uint32_t> g_table_n{0};

uint64_t g_next_life = 1;
struct Life {
    uint64_t id = g_next_life++;  // created on the tick only
    std::atomic<bool> alive{true};
};
using Lives = std::unordered_map<KilnEntity, std::shared_ptr<Life>>;
Lives g_lives;  // tick only; hooks read the immutable published index
std::atomic<std::shared_ptr<const Lives>> g_life_index;
std::atomic<uintptr_t> g_storage{0};
int64_t g_storage_offset = -1;
// A kiln.gate.functions subscription, added when the first creature relation needs it and unsubscribed when none is left.
KilnHandle g_destroy_h = 0;
uintptr_t g_destroy_at = 0;
// The target kiln.gate.functions refused the observer on. entity_support() runs for every tracked creature on every tick:
// a refusal is final for that target. A retry is only sound for another one (g_destroy_at resolved again).
uintptr_t g_destroy_refused_at = 0;
bool g_lifecycle = false;

std::shared_ptr<Life> life_of(KilnEntity e) {
    auto& life = g_lives[e];
    if (life && life->alive.load(std::memory_order_acquire)) return life;  // in the index already
    life = std::make_shared<Life>();
    g_life_index.store(std::make_shared<const Lives>(g_lives), std::memory_order_release);
    return life;
}

npcai_sight::Published g_seen;  // what the tap reads
// Entry observer (a before subscriber that changes nothing): the destroyed creature's relations are invalid before the
// game's DestroyEntity runs, so before memory can be recycled, including a destroy followed by a create in the same
// step and a job thread asking about the component's address while the destroy runs. An observe subscriber would run
// only after the destroy returned. A refused destroy conservatively drops overrides too; it can never transfer them to
// another entity.
void on_destroy_entity(gf::spawn::destroyEntity::BeforeEvent& ev) {
    const auto storage = g_storage.load(std::memory_order_acquire);
    if (!storage || reinterpret_cast<uintptr_t>(ev.storage) != storage) return;
    if (auto lives = g_life_index.load(std::memory_order_acquire)) {
        auto it = lives->find(static_cast<KilnEntity>(ev.entity));
        if (it != lives->end()) it->second->alive.store(false, std::memory_order_seq_cst);
    }
    g_seen.forget(static_cast<uint32_t>(ev.entity));  // after its token: Settings::step looks at that one last
}

struct Row {
    uint32_t owner;
    uint8_t rel[256];
    std::shared_ptr<Life> life;
};
std::unordered_map<KilnEntity, Row> g_rows;

struct PairKey {
    KilnEntity a, b;
    bool operator<(const PairKey& o) const { return a != o.a ? a < o.a : b < o.b; }
};
struct Pair {
    uint32_t owner;
    uint8_t rel;
    uint64_t until;  // GetTickCount64 ms; 0 = until cleared
    std::shared_ptr<Life> a, b;
};
using Pairs = std::map<PairKey, Pair>;
Pairs g_pairs;
Pairs g_overs;  // since 1.0 (KILN_REL_OVER): marks on top of the pairs, which keep their own value under them

// From how much of its sight a foe sees one entity (sight.h).
npcai_sight::Settings<std::shared_ptr<Life>> g_sight;

// ------------------------------------------------------------------------------------- published map (job read) ----
// Open addressing on the Faction component's address. A row slot points at its 256 relations; pairs hash both
// addresses. Readers retain immutable snapshots; publishing again never mutates a snapshot a worker still uses.
struct Snapshot {
    struct RowSlot {
        const uint8_t* key;
        const uint8_t* rel;
        std::shared_ptr<Life> life;
    };
    struct PairSlot {
        const uint8_t* a;
        const uint8_t* b;
        uint8_t rel;
        std::shared_ptr<Life> la, lb;
    };
    struct ShieldSlot {
        const uint8_t* key;
        std::shared_ptr<Life> life;
    };
    std::vector<RowSlot> rows;    // power of two, empty key = free
    std::vector<PairSlot> pairs;  // power of two
    std::vector<ShieldSlot> shields;  // power of two: villagers with a combat body no one fights now, sheltered players
    std::vector<uint8_t> row_data;
    uint32_t mapped = 0;
};
std::atomic<std::shared_ptr<const Snapshot>> g_live;
std::atomic<uint32_t> g_rows_n{0}, g_pairs_n{0};

inline size_t ptr_hash(const void* p) {
    auto x = reinterpret_cast<uintptr_t>(p);
    x ^= x >> 17;
    x *= 0xed5ad4bbu;
    x ^= x >> 11;
    return static_cast<size_t>(x);
}

inline const uint8_t* find_row(const Snapshot* s, const uint8_t* key) {
    if (s->rows.empty()) return nullptr;
    const size_t mask = s->rows.size() - 1;
    for (size_t i = ptr_hash(key) & mask, n = 0; n < s->rows.size(); i = (i + 1) & mask, ++n) {
        const auto& r = s->rows[i];
        if (!r.key) return nullptr;
        if (r.key == key) return r.life->alive.load(std::memory_order_acquire) ? r.rel : nullptr;
    }
    return nullptr;
}

inline bool find_shield(const Snapshot* s, const uint8_t* key) {
    if (s->shields.empty()) return false;
    const size_t mask = s->shields.size() - 1;
    for (size_t i = ptr_hash(key) & mask, n = 0; n < s->shields.size(); i = (i + 1) & mask, ++n) {
        const auto& r = s->shields[i];
        if (!r.key) return false;
        if (r.key == key) return r.life->alive.load(std::memory_order_acquire);
    }
    return false;
}

inline uint8_t find_pair(const Snapshot* s, const uint8_t* a, const uint8_t* b) {
    if (s->pairs.empty()) return 0;
    const size_t mask = s->pairs.size() - 1;
    for (size_t i = (ptr_hash(a) * 31 + ptr_hash(b)) & mask, n = 0; n < s->pairs.size(); i = (i + 1) & mask, ++n) {
        const auto& p = s->pairs[i];
        if (!p.a) return 0;
        if (p.a == a && p.b == b)
            return p.la->alive.load(std::memory_order_acquire) && p.lb->alive.load(std::memory_order_acquire) ? p.rel : 0;
    }
    return 0;
}

// ---------------------------------------------------------------------------------------------------- hooks ----
enum : uint32_t { kHostile = 1, kHostileValue = 2, kFriend = 4, kFriendOpt = 8, kFriendValue = 16 };
// kiln.gate.functions subscriptions: added with the first relation, unsubscribed when the last one goes.
std::array<KilnHandle, 5> g_h{};
uint32_t g_resolved = 0;
// After kMaxCycles subscribe/unsubscribe cycles the subscriptions stay active through idle spells and just answer nothing.
constexpr uint32_t kMaxCycles = 64;
uint32_t g_cycles = 0;  // sets of subscriptions added so far (tick thread)
std::atomic<uint32_t> g_installed{0};
std::atomic<bool> g_answering{false}, g_install_failed{false};
thread_local bool t_bypass_faction = false;

struct BypassGuard {
    bool prev;
    BypassGuard() noexcept : prev(t_bypass_faction) { t_bypass_faction = true; }
    ~BypassGuard() noexcept { t_bypass_faction = prev; }
};

std::atomic<uint64_t> g_calls{0}, g_answered{0}, g_by_pair{0}, g_by_row{0}, g_by_table{0}, g_by_shield{0};

// b is a villager with a combat body no one fights now (the shield): a's Hostile check about b answers no
bool shielded(const uint8_t* b) {
    if (!b) return false;
    auto s = g_live.load(std::memory_order_acquire);
    return s && find_shield(s.get(), b);
}

// a's relation toward b, by their Faction components; 0 = the game's
uint8_t relation_ptr(const uint8_t* a, const uint8_t* b, bool counted = true) {
    if (!a || !b) return 0;
    if (auto s = g_live.load(std::memory_order_acquire)) {
        if (uint8_t r = find_pair(s.get(), a, b)) {
            if (counted) g_by_pair.fetch_add(1, std::memory_order_relaxed);
            return r;
        }
        if (const uint8_t* row = find_row(s.get(), a)) {
            if (uint8_t r = row[*b]) {
                if (counted) g_by_row.fetch_add(1, std::memory_order_relaxed);
                return r;
            }
        }
    }
    if (g_table_n.load(std::memory_order_relaxed)) {
        if (uint8_t r = g_table[(static_cast<uint32_t>(*a) << 8) | *b].load(std::memory_order_relaxed)) {
            if (counted) g_by_table.fetch_add(1, std::memory_order_relaxed);
            return r;
        }
    }
    return 0;
}

uint8_t relation_val(uint8_t a, uint8_t b) {
    if (!g_table_n.load(std::memory_order_relaxed)) return 0;
    uint8_t r = g_table[(static_cast<uint32_t>(a) << 8) | b].load(std::memory_order_relaxed);
    if (r) g_by_table.fetch_add(1, std::memory_order_relaxed);
    return r;
}

inline int hostile_of(uint8_t r) { return r == KILN_REL_HOSTILE ? 1 : r ? 0 : -1; }
inline int friend_of(uint8_t r) { return r == KILN_REL_FRIENDLY ? 1 : r ? 0 : -1; }

void on_hostile_before(gf::npcai::factionHostile::BeforeEvent& ev) {
    if (t_bypass_faction || !g_answering.load(std::memory_order_acquire)) return;
    const auto* a = static_cast<const uint8_t*>(ev.factionA);
    const auto* b = static_cast<const uint8_t*>(ev.factionB);
    g_calls.fetch_add(1, std::memory_order_relaxed);
    if (shielded(b)) {
        g_answered.fetch_add(1, std::memory_order_relaxed);
        g_by_shield.fetch_add(1, std::memory_order_relaxed);
        ev.cancel(false);
        return;
    }
    if (int v = hostile_of(relation_ptr(a, b)); v >= 0) {
        g_answered.fetch_add(1, std::memory_order_relaxed);
        ev.cancel(v != 0);
    }
}

void on_friend_before(gf::npcai::factionFriend::BeforeEvent& ev) {
    if (t_bypass_faction || !g_answering.load(std::memory_order_acquire)) return;
    const auto* a = static_cast<const uint8_t*>(ev.factionA);
    const auto* b = static_cast<const uint8_t*>(ev.factionB);
    g_calls.fetch_add(1, std::memory_order_relaxed);
    if (int v = friend_of(relation_ptr(a, b)); v >= 0) {
        g_answered.fetch_add(1, std::memory_order_relaxed);
        ev.cancel(v != 0);
    }
}

void on_friend_opt_before(gf::npcai::factionFriendOpt::BeforeEvent& ev) {
    if (t_bypass_faction || !g_answering.load(std::memory_order_acquire)) return;
    const auto* a = static_cast<const uint8_t*>(ev.factionA);
    const auto* b = static_cast<const uint8_t*>(ev.factionB);
    g_calls.fetch_add(1, std::memory_order_relaxed);
    if (int v = friend_of(relation_ptr(a, b)); v >= 0) {
        g_answered.fetch_add(1, std::memory_order_relaxed);
        ev.cancel(v != 0);
    }
}

void on_hostile_value_after(gf::npcai::factionHostileValue::AfterEvent& ev) {
    if (ev.cancelled() || t_bypass_faction || !g_answering.load(std::memory_order_acquire)) return;
    g_calls.fetch_add(1, std::memory_order_relaxed);
    if (int v = hostile_of(relation_val(ev.factionA, ev.factionB)); v >= 0) {
        g_answered.fetch_add(1, std::memory_order_relaxed);
        ev.set_result(v != 0);
    }
}

void on_friend_value_after(gf::npcai::factionFriendValue::AfterEvent& ev) {
    if (ev.cancelled() || t_bypass_faction || !g_answering.load(std::memory_order_acquire)) return;
    g_calls.fetch_add(1, std::memory_order_relaxed);
    if (int v = friend_of(relation_val(ev.factionA, ev.factionB)); v >= 0) {
        g_answered.fetch_add(1, std::memory_order_relaxed);
        ev.set_result(v != 0);
    }
}

const char* const kNames[5] = {gf::npcai::factionHostile::kId, gf::npcai::factionHostileValue::kId, gf::npcai::factionFriend::kId,
                               gf::npcai::factionFriendOpt::kId, gf::npcai::factionFriendValue::kId};

void unsub(KilnHandle& h) {
    if (!h) return;
    if (const auto* api = gf::bound(); api && api->unsubscribe) api->unsubscribe(h);
    h = 0;
}

void resolve() {
    g_resolved = 0;
    if (gf::npcai::factionHostile::is_resolved()) g_resolved |= kHostile;
    if (gf::npcai::factionHostileValue::is_resolved()) g_resolved |= kHostileValue;
    if (gf::npcai::factionFriend::is_resolved()) g_resolved |= kFriend;
    if (gf::npcai::factionFriendOpt::is_resolved()) g_resolved |= kFriendOpt;
    if (gf::npcai::factionFriendValue::is_resolved()) g_resolved |= kFriendValue;
}

// Require the whole family: a partial override can make the same pair both hostile and friendly.
bool usable() { return g_resolved == 0x1f; }

// Checked before game entry: subscriptions go in with the first relation.
bool prepare() { return usable() && gf::bound() != nullptr; }

void uninstall() {
    g_answering.store(false, std::memory_order_release);
    for (int i = 0; i < 5; ++i) {
        if (!g_h[i]) continue;
        unsub(g_h[i]);
        g_installed.fetch_and(~(1u << i));
    }
    if (g_lives.empty() && g_destroy_h) unsub(g_destroy_h);
}

// No relation is left (or the world is gone): answers stop now. The subscriptions come out too, unless they have come
// and gone kMaxCycles times already.
void idle() {
    if (g_cycles >= kMaxCycles && g_installed.load() == 0x1f) {
        g_answering.store(false, std::memory_order_release);
        return;
    }
    uninstall();
}

gf::Subscription subscribe_faction(int i) {
    switch (i) {
        case 0: return gf::npcai::factionHostile::before(g_owner, &on_hostile_before, 0, 0, "npcai.factionHostile");
        case 1: return gf::npcai::factionHostileValue::after(g_owner, &on_hostile_value_after, 0, 0, "npcai.factionHostileValue");
        case 2: return gf::npcai::factionFriend::before(g_owner, &on_friend_before, 0, 0, "npcai.factionFriend");
        case 3: return gf::npcai::factionFriendOpt::before(g_owner, &on_friend_opt_before, 0, 0, "npcai.factionFriendOpt");
        case 4: return gf::npcai::factionFriendValue::after(g_owner, &on_friend_value_after, 0, 0, "npcai.factionFriendValue");
        default: return {};
    }
}

bool install() {
    if (g_install_failed.load()) return false;
    if (g_installed.load() == 0x1f) {
        g_answering.store(true, std::memory_order_release);
        return true;
    }
    if (g_installed.load() == 0) ++g_cycles;
    for (int i = 0; i < 5; ++i) {
        if (g_h[i]) continue;
        auto sub = subscribe_faction(i);
        if (!sub) {
            NA_W("the hook on %s failed (%d); the game decides alone", kNames[i], sub.status());
            uninstall();
            g_install_failed.store(true);
            return false;
        }
        g_h[i] = sub.release();
        g_installed.fetch_or(1u << i);
    }
    g_answering.store(true, std::memory_order_release);
    return true;
}

bool entity_support() {
    if (!g_world || !g_faction_hash || !g_destroy_at || !g_lifecycle || !server_world_ok()) return false;
    g_storage.store(g_api->server_world() + static_cast<uintptr_t>(g_storage_offset), std::memory_order_release);
    if (g_destroy_h) return true;
    if (g_destroy_refused_at == g_destroy_at) return false;  // refused on this target already: no second subscribe
    auto sub = gf::spawn::destroyEntity::before(g_owner, &on_destroy_entity, 0, 0, "npcai.destroyEntity");
    if (!sub) {
        g_destroy_refused_at = g_destroy_at;
        NA_W("the entity lifetime observer did not install (%d): per-creature relations are refused", sub.status());
        return false;
    }
    g_destroy_h = sub.release();
    return true;
}

// ------------------------------------------------------------------------------------------------ sight ----
using SightTap = gf::npcai::sightRange::tap_seenFrom;
kiln::decisions::WorldGate g_sight_gate;  // the server world's own programs: a hosting client steps other worlds too
int64_t g_sight_context = -1;             // the ProgramContext's place in the function's frame
gf::Subscription g_sight_sub;
bool g_sight_failed = false;

// Job threads, once for each foe and each candidate near it. The game has the distance ready, its own factors in it.
void on_sight(SightTap::ModifyEvent& ev) {
    if (ev.alarmed) return;  // this foe is after it already: the game's own rule for that one stays
    const float factor = g_seen.factor(ev.seen);
    if (factor == 1.0f || !ev.frameBase) return;
    const void* context = nullptr;
    std::memcpy(&context, static_cast<const uint8_t*>(ev.frameBase) + g_sight_context, sizeof context);
    if (g_sight_gate.owns(context, g_api->server_world())) ev.distance *= factor;
}

// Would sight_set work now: this build has all it needs, nothing was refused, and a server world runs here.
bool sight_available() {
    return !g_sight_failed && g_sight_context > 0 && g_sight_gate.layout_known() && SightTap::is_resolved() && g_world && g_faction_hash &&
           g_lifecycle && g_destroy_at && g_destroy_refused_at != g_destroy_at && server_world_ok();
}

// In Pre. Nothing is hooked until a mod sets something; the subscription goes when nothing is set.
void sight_step() {
    g_sight.step(GetTickCount64(), [](uint32_t e) { return g_world->exists(e) != 0; }, g_seen);
    if (!g_seen.any()) {
        g_sight_sub.reset();
        return;
    }
    if (g_sight_sub || g_sight_failed) return;
    if (g_sight_sub = SightTap::modify(g_owner, &on_sight, 0, KILN_GF_SUB_NO_CALLER, "npcai.sightRange"); g_sight_sub) return;
    g_sight_failed = true;
    g_sight.clear(), g_seen.publish({});  // nothing set counts here, and sight_get says so
    NA_W("how far foes see one entity cannot be changed here: the hook did not go in (%d); foes see as the game says", g_sight_sub.status());
}

void sight_clear() {
    g_sight.clear();
    g_seen.publish({});
    g_sight_sub.reset();
}

// ------------------------------------------------------------------------------------------------ Pre ----
bool g_dirty_table = false;

// Each cell is atomic: callers of relation_get and the game may read while a tick updates it.
void rebuild_table() {
    static uint8_t next[256 * 256];
    std::memset(next, 0, sizeof next);
    std::map<uint16_t, Cell> best;
    for (auto& [o, cells] : g_cells)
        for (auto& [k, c] : cells)
            if (auto it = best.find(k); it == best.end() || it->second.seq < c.seq) best[k] = c;
    for (auto& [k, c] : best) next[k] = c.rel;
    for (size_t i = 0; i < sizeof next; ++i)
        g_table[i].store(next[i], std::memory_order_relaxed);
    g_table_n.store(static_cast<uint32_t>(best.size()), std::memory_order_relaxed);
    g_dirty_table = false;
}

const uint8_t* faction_of(KilnEntity e) {
    if (!g_world || !g_faction_hash || !e) return nullptr;
    uint32_t size = 0;
    auto* p = static_cast<const uint8_t*>(g_world->component(e, g_faction_hash, &size));
    return p && size >= 1 ? p : nullptr;
}

// ------------------------------------------------------------------- villager combat bodies (tick) ----
const KilnVillagerGuardApi* g_guard = nullptr;  // kiln.combat.villagers: the owning mods' orders (optional)
uint32_t g_npc_hash = 0, g_health_hash = 0;
bool g_vb_checked = false, g_vb_armed = false;
uint64_t g_vb_pre = 0;
constexpr uint64_t kVbScanEvery = 25;  // Pre runs between scans for new villagers (about a second on a server)
std::unordered_map<KilnEntity, std::shared_ptr<Life>> g_bodies;  // villagers with a combat body seen by the scans
std::unordered_set<KilnEntity> g_shielded;                        // of those, the ones no one fights now

bool body_row_on() {
    if (!g_api->service) return false;
    const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(KilnStr{KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1}, 1));
    static const char kRow[] = "villagers.combat.body";
    KilnCapRow r{};
    r.size = sizeof r;
    return caps && caps->find && caps->find(KilnStr{kRow, sizeof kRow - 1}, &r) == KILN_OK && r.state == KILN_CAP_AVAILABLE;
}

bool fights_now(KilnEntity e) {
    if (!g_guard || !g_guard->mode) return false;  // no orders here: every one a civilian
    uint32_t flags = 0;
    return g_guard->mode(e, &flags) == KILN_VILLAGER_FIGHTING && (flags & KILN_VILLAGER_TARGETABLE);
}

void villager_shields() {
    if (!g_vb_checked) {
        if (!g_world || !server_world_ok()) return;
        g_vb_checked = true;
        g_vb_armed = body_row_on() && g_world->find && g_npc_hash && g_health_hash;
        if (!g_vb_armed) return;
        if (!entity_support()) {
            g_vb_armed = false;
            NA_W("villager combat bodies are here and the entity lifetime observer is not: no villager is shielded from enemies' targeting "
                 "(kiln.combat still drops every hit on a civilian)");
            return;
        }
        NA_I("villager combat bodies are here: a villager with one is no one's hostile target unless his mod's order says he fights and may "
             "be attacked");
    }
    if (!g_vb_armed || !entity_support()) return;  // entity_support: this world's storage for the lifetime observer
    if (g_vb_pre++ % kVbScanEvery == 0) {
        static std::vector<KilnEntity> buf(8192);
        uint32_t n = 0;
        if (g_world->find(g_npc_hash, buf.data(), static_cast<uint32_t>(buf.size()), &n) == KILN_OK)
            for (uint32_t i = 0; i < n && i < buf.size(); ++i) {
                uint32_t size = 0;
                if (!g_bodies.count(buf[i]) && g_world->component(buf[i], g_health_hash, &size)) g_bodies[buf[i]] = life_of(buf[i]);
            }
    }
    g_shielded.clear();
    for (auto it = g_bodies.begin(); it != g_bodies.end();) {
        if (!it->second->alive.load(std::memory_order_acquire) || !g_world->exists(it->first)) {
            it = g_bodies.erase(it);
            continue;
        }
        if (!fights_now(it->first)) g_shielded.insert(it->first);
        ++it;
    }
}

// ------------------------------------------------------------------- sheltered players (tick) ----
const KilnCombatShelterApi* g_shelter = nullptr;                     // kiln.combat.shelter (optional)
std::unordered_map<KilnEntity, std::shared_ptr<Life>> g_sheltered;  // the players shielded now, with their lifetime

void sheltered_players() {
    static KilnEntity buf[1024];
    const uint32_t n = g_shelter ? std::min<uint32_t>(g_shelter->list(buf, 1024), 1024) : 0;
    if (!n) {
        g_sheltered.clear();
        return;
    }
    entity_support();  // the lifetime observer where it can go in: a player's slot dies with their entity
    std::unordered_map<KilnEntity, std::shared_ptr<Life>> next;
    for (uint32_t i = 0; i < n; ++i) {
        const KilnEntity e = buf[i];
        if (!g_world->exists(e)) continue;
        auto it = g_sheltered.find(e);
        next[e] = it != g_sheltered.end() && it->second->alive.load(std::memory_order_acquire) ? it->second : life_of(e);
    }
    g_sheltered.swap(next);
}

size_t pow2(size_t n) {
    size_t s = 16;
    while (s < n * 2) s <<= 1;
    return s;
}

void publish() {
    const uint64_t now = GetTickCount64();
    for (Pairs* pairs : {&g_pairs, &g_overs})
        for (auto it = pairs->begin(); it != pairs->end();)
            it = (it->second.until && it->second.until <= now) || !it->second.a->alive.load(std::memory_order_acquire) ||
                         !it->second.b->alive.load(std::memory_order_acquire) || !g_world->exists(it->first.a) || !g_world->exists(it->first.b)
                     ? pairs->erase(it)
                     : std::next(it);
    const size_t pair_count = g_pairs.size() + g_overs.size();
    auto next = std::make_shared<Snapshot>();
    Snapshot& s = *next;
    s.rows.assign(g_rows.empty() ? 0 : pow2(g_rows.size()), Snapshot::RowSlot{});
    s.pairs.assign(pair_count ? pow2(pair_count) : 0, Snapshot::PairSlot{});
    const size_t shields = g_shielded.size() + g_sheltered.size();
    s.shields.assign(shields ? pow2(shields) : 0, Snapshot::ShieldSlot{});
    s.row_data.resize(g_rows.size() * 256);
    s.mapped = 0;
    std::unordered_map<KilnEntity, const uint8_t*> cache;
    auto fac = [&](KilnEntity e) -> const uint8_t* {
        auto it = cache.find(e);
        if (it != cache.end()) return it->second;
        const uint8_t* p = faction_of(e);
        cache[e] = p;
        if (p) ++s.mapped;
        return p;
    };
    size_t k = 0;
    for (auto it = g_rows.begin(); it != g_rows.end();) {
        if (!it->second.life->alive.load(std::memory_order_acquire) || !g_world->exists(it->first)) {
            it = g_rows.erase(it);
            continue;
        }
        if (const uint8_t* key = fac(it->first)) {
            uint8_t* data = s.row_data.data() + k * 256;
            std::memcpy(data, it->second.rel, 256);
            ++k;
            const size_t mask = s.rows.size() - 1;
            for (size_t i = ptr_hash(key) & mask;; i = (i + 1) & mask)
                if (!s.rows[i].key) {
                    s.rows[i] = {key, data, it->second.life};
                    break;
                }
        }
        ++it;
    }
    // one slot for two entities: the mark where there is one, so the hooks look up one answer as before
    auto pair_slot = [&](const PairKey& key, const Pair& pair) {
        const uint8_t* a = fac(key.a);
        const uint8_t* b = fac(key.b);
        if (!a || !b) return;
        const size_t mask = s.pairs.size() - 1;
        for (size_t i = (ptr_hash(a) * 31 + ptr_hash(b)) & mask;; i = (i + 1) & mask)
            if (!s.pairs[i].a) {
                s.pairs[i] = {a, b, pair.rel, pair.a, pair.b};
                return;
            }
    };
    for (const auto& [key, over] : g_overs) pair_slot(key, over);
    for (const auto& [key, pair] : g_pairs)
        if (g_overs.empty() || !g_overs.count(key)) pair_slot(key, pair);
    auto shield = [&](const uint8_t* key, const std::shared_ptr<Life>& life) {
        const size_t mask = s.shields.size() - 1;
        for (size_t i = ptr_hash(key) & mask;; i = (i + 1) & mask) {
            if (s.shields[i].key == key) return;  // one slot per Faction component
            if (!s.shields[i].key) {
                s.shields[i] = {key, life};
                return;
            }
        }
    };
    for (KilnEntity e : g_shielded) {
        const uint8_t* key = fac(e);
        auto life = g_bodies.find(e);
        if (key && life != g_bodies.end()) shield(key, life->second);
    }
    for (const auto& [e, life] : g_sheltered)
        if (const uint8_t* key = fac(e)) shield(key, life);
    g_rows_n.store(static_cast<uint32_t>(g_rows.size()));
    g_pairs_n.store(static_cast<uint32_t>(pair_count));
    g_live.store(std::move(next), std::memory_order_release);
    // Keep lifetime tokens until destruction; managed summons also use them without a relation row.
    for (auto it = g_lives.begin(); it != g_lives.end();)
        it = !it->second->alive.load(std::memory_order_acquire) || !g_world->exists(it->first) ? g_lives.erase(it) : std::next(it);
    g_life_index.store(std::make_shared<const Lives>(g_lives), std::memory_order_release);
}

void KILN_CALL on_pre(const KilnTickInfo*, void*) {
    if (g_dirty_table) rebuild_table();
    if (g_world && server_world_ok()) villager_shields();
    if (g_world && server_world_ok()) sheltered_players();
    if (g_world && server_world_ok()) publish();
    if (g_world && server_world_ok()) sight_step();
    const bool want = g_table_n.load(std::memory_order_relaxed) || !g_rows.empty() || !g_pairs.empty() || !g_overs.empty() || !g_shielded.empty() ||
                      !g_sheltered.empty();
    if (want && !g_answering.load(std::memory_order_relaxed)) {
        if (!install()) {
            // keep the settings; the game answers alone
            static bool warned = false;
            if (!warned) NA_W("relations are set, and the faction hooks could not go in: the game decides alone");
            warned = true;
        }
    }
    if (!want) {
        g_live.store(nullptr, std::memory_order_release);
        idle();
    }
}

// ------------------------------------------------------------------------------------------------ API ----
uint32_t KILN_CALL owner_open(KilnStr name) {
    std::lock_guard<std::mutex> g(g_owner_mu);
    std::string n(name.ptr ? name.ptr : "", name.ptr ? name.len : 0);
    auto it = g_owner_ids.find(n);
    if (it != g_owner_ids.end()) return it->second;
    const uint32_t id = g_next_owner++;
    g_owner_ids[n] = id;
    return id;
}

KilnResult KILN_CALL owner_release(uint32_t owner) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (g_cells.erase(owner)) rebuild_table();
    for (auto it = g_rows.begin(); it != g_rows.end();) it = it->second.owner == owner ? g_rows.erase(it) : std::next(it);
    for (Pairs* pairs : {&g_pairs, &g_overs}) std::erase_if(*pairs, [owner](const auto& p) { return p.second.owner == owner; });
    g_sight.release(owner);
    return KILN_OK;
}

KilnResult KILN_CALL relation_set(uint32_t owner, uint8_t a, uint8_t b, uint32_t relation) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!owner || relation > KILN_REL_NEUTRAL) return KILN_ERR_INVALID_ARGUMENT;
    if (!usable() || g_install_failed.load()) return KILN_ERR_UNAVAILABLE;
    const uint16_t k = static_cast<uint16_t>((a << 8) | b);
    if (relation == KILN_REL_GAME) {
        auto it = g_cells.find(owner);
        if (it != g_cells.end() && it->second.erase(k)) g_dirty_table = true;
    } else {
        g_cells[owner][k] = Cell{static_cast<uint8_t>(relation), g_seq++};
        g_dirty_table = true;
    }
    // The table takes effect at once through atomic cells; hooks go in at the next Pre.
    rebuild_table();
    return KILN_OK;
}

uint32_t KILN_CALL relation_get(uint8_t a, uint8_t b) { return g_table[(static_cast<uint32_t>(a) << 8) | b].load(std::memory_order_relaxed); }

KilnResult KILN_CALL entity_row(uint32_t owner, KilnEntity e, const uint8_t* row) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!owner || !e) return KILN_ERR_INVALID_ARGUMENT;
    if (!usable() || g_install_failed.load()) return KILN_ERR_UNAVAILABLE;
    if (!row) {
        if (auto it = g_rows.find(e); it != g_rows.end() && it->second.owner == owner) g_rows.erase(it);
        return KILN_OK;
    }
    for (int i = 0; i < 256; ++i)
        if (row[i] > KILN_REL_NEUTRAL) return KILN_ERR_INVALID_ARGUMENT;
    if (g_world && !g_world->exists(e)) return KILN_ERR_NOT_FOUND;
    bool any = false;
    for (int i = 0; i < 256; ++i) any |= row[i] != KILN_REL_GAME;
    if (!any) return entity_row(owner, e, nullptr);
    if (!entity_support()) return KILN_ERR_UNAVAILABLE;
    Row r{owner, {}, life_of(e)};
    std::memcpy(r.rel, row, 256);
    g_rows[e] = r;
    return KILN_OK;
}

KilnResult KILN_CALL pair_set(uint32_t owner, KilnEntity e, KilnEntity other, uint32_t relation, float seconds) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    Pairs& pairs = relation & KILN_REL_OVER ? g_overs : g_pairs;
    relation &= ~KILN_REL_OVER;
    if (!owner || !e || !other || relation > KILN_REL_NEUTRAL || !std::isfinite(seconds) || seconds < 0 || seconds > 86400) return KILN_ERR_INVALID_ARGUMENT;
    if (!usable() || g_install_failed.load()) return KILN_ERR_UNAVAILABLE;
    if (relation == KILN_REL_GAME) {
        auto it = pairs.find(PairKey{e, other});
        if (it != pairs.end() && it->second.owner == owner) pairs.erase(it);
        return KILN_OK;
    }
    if (!entity_support()) return KILN_ERR_UNAVAILABLE;
    if (!g_world->exists(e) || !g_world->exists(other)) return KILN_ERR_NOT_FOUND;
    const uint64_t until = seconds > 0 ? GetTickCount64() + static_cast<uint64_t>(seconds * 1000.0f) : 0;
    pairs[PairKey{e, other}] = Pair{owner, static_cast<uint8_t>(relation), until, life_of(e), life_of(other)};
    return KILN_OK;
}

KilnResult KILN_CALL pair_clear(uint32_t owner, KilnEntity e) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    for (Pairs* pairs : {&g_pairs, &g_overs})
        for (auto it = pairs->lower_bound(PairKey{e, 0}); it != pairs->end() && it->first.a == e;)
            it = it->second.owner == owner ? pairs->erase(it) : std::next(it);
    return KILN_OK;
}

KilnResult KILN_CALL query(KilnEntity a, KilnEntity b, uint32_t* hostile, uint32_t* friendly) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!usable() || g_install_failed.load()) return KILN_ERR_UNAVAILABLE;
    const uint8_t* fa = faction_of(a);
    const uint8_t* fb = faction_of(b);
    if (!fa || !fb) return KILN_ERR_NOT_FOUND;
    // as the hooks answer (they may not be in before the next Pre): Kiln's relation, else the game's own code past Kiln's
    // subscribers (priority 0) and every link outside them, as the old link's continuation: another mod's hook on the
    // faction functions sees the game's calls, not this diagnostic query
    const uint8_t r = relation_ptr(fa, fb, false);
    uint8_t opt[2] = {0, 0};
    if (hostile) {
        if (hostile_of(r) >= 0) {
            *hostile = static_cast<uint32_t>(hostile_of(r));
        } else {
            BypassGuard bypass;
            const auto res = gf::npcai::factionHostile::call_downstream(g_owner, 0, const_cast<uint8_t*>(fa), const_cast<uint8_t*>(fb));
            *hostile = (res && res.value) ? 1u : 0u;
        }
    }
    if (friendly) {
        if (friend_of(r) >= 0) {
            *friendly = static_cast<uint32_t>(friend_of(r));
        } else {
            BypassGuard bypass;
            const auto res = gf::npcai::factionFriendOpt::call_downstream(g_owner, 0, const_cast<uint8_t*>(fa), const_cast<uint8_t*>(fb), opt);
            *friendly = (res && res.value) ? 1u : 0u;
        }
    }
    return KILN_OK;
}

KilnResult KILN_CALL query_factions(uint8_t a, uint8_t b, uint32_t* hostile, uint32_t* friendly) {
    if (!usable() || g_install_failed.load()) return KILN_ERR_UNAVAILABLE;
    const uint8_t r = g_table[(static_cast<uint32_t>(a) << 8) | b].load(std::memory_order_relaxed);
    if (hostile) {
        if (hostile_of(r) >= 0) {
            *hostile = static_cast<uint32_t>(hostile_of(r));
        } else {
            BypassGuard bypass;
            const auto res = gf::npcai::factionHostileValue::call_downstream(g_owner, 0, a, b);
            *hostile = (res && res.value) ? 1u : 0u;
        }
    }
    if (friendly) {
        if (friend_of(r) >= 0) {
            *friendly = static_cast<uint32_t>(friend_of(r));
        } else {
            BypassGuard bypass;
            const auto res = gf::npcai::factionFriendValue::call_downstream(g_owner, 0, a, b);
            *friendly = (res && res.value) ? 1u : 0u;
        }
    }
    return KILN_OK;
}

KilnResult KILN_CALL status(KilnNpcAiStatus* out) {
    if (!out || out->size < sizeof(KilnNpcAiStatus)) return KILN_ERR_INVALID_ARGUMENT;
    out->resolved = g_resolved;
    out->installed = g_installed;
    out->relations = g_table_n.load(std::memory_order_relaxed);
    out->rows = g_rows_n.load();
    out->pairs = g_pairs_n.load();
    auto s = g_live.load(std::memory_order_acquire);
    out->mapped = s ? s->mapped : 0;
    out->reserved = g_install_failed.load() ? 1u : 0u;
    out->calls = g_calls.load(std::memory_order_relaxed);
    out->answered = g_answered.load(std::memory_order_relaxed);
    out->by_pair = g_by_pair.load(std::memory_order_relaxed);
    out->by_row = g_by_row.load(std::memory_order_relaxed);
    out->by_table = g_by_table.load(std::memory_order_relaxed);
    return KILN_OK;
}

uint64_t KILN_CALL entity_lifetime(KilnEntity e) {
    if (!on_tick() || !entity_support() || !g_world->exists(e)) return 0;
    auto it = g_lives.find(e);
    return it != g_lives.end() && it->second->alive.load(std::memory_order_acquire) ? it->second->id : life_of(e)->id;
}

uint64_t KILN_CALL tick_step() {
    KilnTickInfo info{};
    info.size = sizeof info;
    return g_api->tick_info && g_api->tick_info(&info) == KILN_OK ? info.step : 0;
}

KilnResult KILN_CALL sight_set(uint32_t owner, KilnEntity e, float factor, float seconds) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    // uint64_t millisecond deadline safety bound (~31,700 years); avoids UB converting huge float seconds * 1000 to uint64_t.
    constexpr float kMaxSightSeconds = 1.0e12f;
    if (!owner || !e || !std::isfinite(factor) || factor < 0 || !std::isfinite(seconds) || seconds < 0 || seconds > kMaxSightSeconds)
        return KILN_ERR_INVALID_ARGUMENT;
    if (factor == 1.0f) {
        g_sight.take_back(e, owner);
        return KILN_OK;
    }
    if (!sight_available() || !entity_support()) return KILN_ERR_UNAVAILABLE;
    if (!g_world->exists(e)) return KILN_ERR_NOT_FOUND;
    const uint64_t until = seconds > 0 ? GetTickCount64() + static_cast<uint64_t>(static_cast<double>(seconds) * 1000.0) : 0;
    g_sight.set(e, owner, {factor, until, life_of(e)});
    return KILN_OK;
}

KilnResult KILN_CALL sight_get(uint32_t owner, KilnEntity e, KilnNpcAiSight* out) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!out || out->size < sizeof(KilnNpcAiSight)) return KILN_ERR_INVALID_ARGUMENT;
    const uint64_t now = GetTickCount64();
    auto left = [now](uint64_t until) { return until ? static_cast<float>(until - now) / 1000.0f : -1.0f; };
    const auto total = g_sight.total(e, now);
    const auto* mine = g_sight.mine(e, owner, now);
    out->available = sight_available() ? 1u : 0u;
    out->factor = total.factor;
    out->seconds = left(total.until);
    out->own_factor = mine ? mine->factor : 1.0f;
    out->own_seconds = mine ? left(mine->until) : -1.0f;
    return KILN_OK;
}

const KilnNpcAiApi kTable = {{sizeof(KilnNpcAiApi), KILN_NPCAI_VERSION},
                             &owner_open,
                             &owner_release,
                             &relation_set,
                             &relation_get,
                             &entity_row,
                             &pair_set,
                             &pair_clear,
                             &query,
                             &query_factions,
                             &status,
                             &entity_lifetime,
                             &tick_step,
                             &sight_set,
                             &sight_get};

void clear_entities() {
    for (auto& [e, life] : g_lives) life->alive.store(false, std::memory_order_release);
    g_live.store(nullptr);
    g_life_index.store(nullptr);
    g_rows.clear();
    g_pairs.clear();
    g_overs.clear();
    g_bodies.clear();
    g_shielded.clear();
    g_sheltered.clear();
    sight_clear();
    g_lives.clear();
    g_rows_n.store(0);
    g_pairs_n.store(0);
    g_storage.store(0);
}

void KILN_CALL on_world(const KilnWorldEvent* ev, void*) {
    if (ev->kind == KILN_WORLD_SERVER && ev->event == KILN_WORLD_STOPPING) {
        clear_entities();
        g_cells.clear();
        rebuild_table();
        idle();  // not uninstall(): past kMaxCycles the links stay in and the next world's relations use them again
    }
}

void KILN_CALL on_unload(void*) {
    clear_entities();
    g_cells.clear();
    for (auto& cell : g_table) cell.store(0);
    g_table_n.store(0);
    uninstall();
}

void KILN_CALL on_ready(void*) {
    g_world = static_cast<const KilnWorldApi*>(g_api->service(KilnStr{KILN_WORLD_SERVICE, sizeof(KILN_WORLD_SERVICE) - 1}, KILN_WORLD_VERSION));
    if (g_world && g_world->component_hash) g_faction_hash = g_world->component_hash(KilnStr{"Faction", 7});
    if (g_world && g_world->component_hash) {
        g_npc_hash = g_world->component_hash(KilnStr{"DynamicActiveNpcState", 21});
        g_health_hash = g_world->component_hash(KilnStr{"Health", 6});
    }
    g_guard = g_api->service ? static_cast<const KilnVillagerGuardApi*>(g_api->service(
                                   KilnStr{KILN_VILLAGER_GUARD_SERVICE, sizeof(KILN_VILLAGER_GUARD_SERVICE) - 1}, KILN_VILLAGER_GUARD_VERSION))
                             : nullptr;
    if (g_guard && g_guard->header.size < sizeof(KilnVillagerGuardApi)) g_guard = nullptr;
    g_shelter = g_api->service ? static_cast<const KilnCombatShelterApi*>(g_api->service(
                                     KilnStr{KILN_COMBAT_SHELTER_SERVICE, sizeof(KILN_COMBAT_SHELTER_SERVICE) - 1}, KILN_COMBAT_SHELTER_VERSION))
                               : nullptr;
    if (g_shelter && (g_shelter->header.size < sizeof(KilnCombatShelterApi) || !g_shelter->list)) g_shelter = nullptr;
    // the lifetime observer goes in with the first creature relation (entity_support)
    if (g_api->constant(KilnStr{"world.storage", 13}, &g_storage_offset) == KILN_OK && g_storage_offset > 0 &&
        gf::spawn::destroyEntity::is_resolved()) {
        g_destroy_at = gf::spawn::destroyEntity::address();
    } else {
        g_destroy_at = 0;
    }
    int64_t storage_kind = -1;
    if (g_api->constant(KilnStr{"storage.kind", 12}, &storage_kind) == KILN_OK) g_sight_gate.set_layout(g_storage_offset, storage_kind);
    if (g_api->constant(KilnStr{"npcai/sight.context", 19}, &g_sight_context) != KILN_OK) g_sight_context = -1;
    if (!g_destroy_at) NA_W("entity lifetime observer unavailable: per-creature relations are refused");
    if (!g_world) NA_W("kiln.world is not here: only the faction table works (no creature's own relations)");
}

}  // namespace

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* api, KilnOwner owner, KilnPluginInfo* info) {
    if (api->abi_version != KILN_ABI_VERSION || api->size < sizeof(KilnApi)) return KILN_ERR_UNAVAILABLE;
    g_api = api;
    g_owner = owner;
    gf::bind_from(api);
    info->id = KilnStr{KILN_NPCAI_SERVICE, sizeof(KILN_NPCAI_SERVICE) - 1};
    info->version = KilnStr{"1", 1};
    info->on_ready = &on_ready;
    info->on_unload = &on_unload;
    resolve();
    if (!usable() || !prepare()) {
        NA_W("the faction functions are not found on this build (0x%x): kiln.npcai is unavailable, the game decides who fights whom", g_resolved);
        return KILN_ERR_UNAVAILABLE;
    }
    KilnHandle h = 0;
    g_lifecycle = api->feature && api->feature(KilnStr{"world.lifecycle", 15}) && api->subscribe_world &&
                  api->subscribe_world(owner, &on_world, nullptr, &h) == KILN_OK;
    if (!g_lifecycle) {
        NA_W("world lifecycle unavailable: kiln.npcai is unavailable so relations cannot outlive their world");
        return KILN_ERR_UNAVAILABLE;
    }
    if (KilnResult rc = api->subscribe_tick(owner, KILN_TICK_PRE, &on_pre, nullptr, &h); rc != KILN_OK) return rc;
    NA_I("resolved 0x%x of 0x1f (Hostile, HostileValue, Friend, FriendOpt, FriendValue); hooks go in with the first relation", g_resolved);
    return api->register_service(owner, KilnStr{KILN_NPCAI_SERVICE, sizeof(KILN_NPCAI_SERVICE) - 1}, &kTable);
}
