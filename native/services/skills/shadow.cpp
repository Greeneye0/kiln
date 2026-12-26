// SPDX-License-Identifier: MIT
// gate: binder playerState (nodes: the shadow table of mod nodes a player unlocked)
// kiln.skills shadow table (shadow.h). The game keeps a player's unlocks in UnlockedSkillNodes (256 id slots, saved
// with the character) and derives PlayerSkillsUi (256 mask bits by tree index, 100 level bytes by levelIndex). Nodes
// past those caps never enter either: their levels live here, per player, and these hooks make the game consult them:
//   IsUnlocked(id, masks, tree)        every "is node X unlocked" of the game (natives, requiredSkill, buffs, camera...)
//   NodeSet(id, unlocked, on, tree)    the unlock / unlearn path of player_skilltree and kiln.progression
//   Reachable(id, ui, tree)            the unlock handler's link check (a shadow node's links)
//   PointsSpent(masks, levels, tree)   every spent-points sum (unlock cost check, login budget check, respec, the screen)
//   Reset(iter, paid)                  the respec (and the login reset when the tree costs more than the points)
//   TreeUi(ctx) [client]               the skill-tree screen's per-frame records: shadow nodes' level and unlocked flag
// Which player a call is about comes from the component address it gets (masks / ui / unlocked): every Pre, the
// players' PlayerSkillsUi and UnlockedSkillNodes addresses are mapped to them (server world), and on a client the local
// player's (and the screen's mask copy). Readers are lock-free (immutable snapshots, retired 64 publishes later);
// writers take a mutex. Unknown addresses (scratch copies) see no shadow levels and cannot change them, unless the
// calling thread named their player with shadow_scope (kiln.progression's sums work on scratch copies).
// Inside the game's join check PointsSpent counts native nodes only: a shadow cost must never reset a native tree.
#include <atomic>
#include <cstdint>

namespace kiln::skills::shadow::detail {

// Packed single-atomic gate for pre_server() and pre_client(): skips player scans, component lookups, mutex locks, and
// vector allocations on every tick when 0 shadow skill nodes and 0 skill-cost rules/waits are active.
struct ShadowActiveFlags {
    static constexpr uint8_t kServer = 1u << 0;  // g_any || g_cost_any || g_cost_wait
    static constexpr uint8_t kClient = 1u << 1;  // g_any || g_cost_any

    std::atomic<uint8_t> bits{0};

    void sync(bool any_shadow_nodes, bool any_cost_rules, bool cost_wait) {
        uint8_t mask = 0;
        if (any_shadow_nodes || any_cost_rules || cost_wait) mask |= kServer;
        if (any_shadow_nodes || any_cost_rules) mask |= kClient;
        bits.store(mask, std::memory_order_release);
    }

    bool server() const { return (bits.load(std::memory_order_acquire) & kServer) != 0; }
    bool client() const { return (bits.load(std::memory_order_acquire) & kClient) != 0; }
};

}  // namespace kiln::skills::shadow::detail

#ifndef KILN_SKILLS_SHADOW_ACTIVE_ONLY

#include "shadow.h"

#include <windows.h>

#include <algorithm>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <deque>
#include <memory>
#include <mutex>
#include <unordered_map>
#include <unordered_set>

#include "cost_ledger.h"
#include "game_functions/skills.g.h"
#include "game_functions/world.g.h"
#include "game_request.h"
#include "login_diagnostic.h"
#include "player_scan.h"
#include "record_layout.h"
#include "services/kiln_client.h"
#include "services/kiln_players.h"
#include "services/kiln_world.h"

namespace kiln::skills::shadow {
namespace {

namespace gf = kiln::gate::functions;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnWorldApi* W = nullptr;
const KilnClientApi* C = nullptr;
const KilnPlayersApi* P = nullptr;  // the players' records: who to map without walking the entity map (player_scan.h)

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
KilnStr kstr(const char* s) { return KilnStr{s, std::strlen(s)}; }

struct Slice {
    const void* ptr;
    uint64_t size;
};

bool g_has_get_component = false;
int64_t L_unlocked = 0x80, L_records = 0, L_masks = 0, L_record = 0x44;
request::Unlocked g_reset_layout;
std::atomic<uint32_t> g_level{0};
// Why the shadow table is off. Set from any thread (sync_shadow_hooks runs inside the NodeSet and Reset AFTERs on job
// threads, a fault's on_disabled on the faulting thread) and read by status calls: string literals only.
std::atomic<const char*> g_why{""};

uint32_t fnv(const char* s, uint32_t h = 0x811c9dc5u) {
    for (; *s; ++s) h = (h ^ static_cast<uint8_t>(*s)) * 0x1000193u;
    return h;
}
const uint32_t H_UI = fnv("PlayerSkillsUi", fnv("keen::ecs::")), H_UNLOCKED = fnv("UnlockedSkillNodes", fnv("keen::ecs::"));
const uint32_t H_PLAYERSTATE = fnv("PlayerState", fnv("keen::ecs::"));
PlayerScan g_scan;  // the server world's tick thread, and the world-stopping event
std::mutex g_scan_mu;

// ---- snapshots ----
struct NodeInfo {
    uint16_t cost = 0;
    uint8_t max = 0;
    std::vector<std::pair<uint32_t, bool>> from;
    std::vector<uint32_t> to;
    // kiln#355: a mod's root. Never taken, as the game never takes its own roots: Reachable answers false, NodeSet refuses it, the
    // table never holds it. Its neighbours count it as a root (their `from` flag, the shadow graph's has_root).
    bool root = false;
};
struct NodesSnap {
    std::unordered_map<uint32_t, NodeInfo> m;
    std::vector<uint32_t> order;
    repair::ShadowGraph sg;
};
struct OwnersSnap {
    std::unordered_map<uintptr_t, uint64_t> m;
};
using Levels = std::unordered_map<uint32_t, uint8_t>;
struct LevelsSnap {
    std::unordered_map<uint64_t, Levels> m;
};

template <class T>
struct Pub {
    std::atomic<const T*> cur{nullptr};
    std::deque<std::unique_ptr<T>> old;  // the publisher's mutex guards it
    void publish(std::unique_ptr<T> p) {
        cur.store(p.get(), std::memory_order_release);
        old.push_back(std::move(p));
        while (old.size() > 64) old.pop_front();
    }
    const T* get() const { return cur.load(std::memory_order_acquire); }
};

std::mutex g_mu;  // publishers, the address lists, the change ring
Pub<NodesSnap> g_nodes;
Pub<repair::Graph> g_native_graph;
Pub<OwnersSnap> g_owners;
Pub<LevelsSnap> g_levels;
std::atomic<bool> g_any{false};          // the tree has shadow nodes
std::atomic<bool> g_bridges_sym{false};  // skills.functions + skills/TreeConnected resolved
std::atomic<bool> g_conn_faulted{false}; // skills/TreeConnected hook faulted
std::atomic<bool> g_bridges_on{false};   // skills/TreeConnected hook is installed and active
std::atomic<int32_t> g_remote_bridges{-1};  // joined client override: -1 = local/unset, 0 = remote off, 1 = remote on
void sync_shadow_hooks();
std::vector<std::pair<uintptr_t, uint64_t>> g_server_addrs, g_client_addrs;
std::vector<std::pair<uintptr_t, uint64_t>> g_server_addrs_scratch, g_client_addrs_scratch;

std::vector<KilnSkillsShadowChange> g_ring;
uint64_t g_seq = 0;

thread_local uint64_t t_scope_key = 0;    // shadow_scope: this thread's scratch copies are this player's
thread_local bool t_native_only = false;  // inside the game's join check

// ---- skill unlock cost (PlayerRules.SkillCost; cost_ledger.h) ----
// Per player: the factor Kiln.Rules gives (1 = the game's price) and the record of what each level taken under it was
// paid. Lock-free snapshots like the levels; writers take g_mu.
struct CostEntry {
    float factor = 1.0f;
    cost::Ledger ledger;
};
struct CostSnap {
    std::unordered_map<uint64_t, CostEntry> m;
};
using NativeNodeFn = bool (*)(uint32_t id, void* tree, NativeNode* out);
NativeNodeFn g_native_node = nullptr;     // skills.cpp: price and levels of a node of the game's tree (SEH-guarded)
std::atomic<bool> g_cost_any{false};      // a factor or a record exists (one load on the vanilla path)
// The game's join check waits for a player's record (login_waits): Kiln.Rules turns it on (cost_wait), and so does any
// factor or saved record given. Keys whose record was given since their player joined; join checks waiting, by list.
std::atomic<bool> g_cost_wait{false};
detail::ShadowActiveFlags g_shadow_active;  // packed acquire/release gate for pre_server() and pre_client()
std::atomic<bool> g_server_scan_stale{false};  // set on server active -> idle so re-activation runs a fresh scan
void sync_shadow_active_locked();
std::mutex g_wait_mu;
std::unordered_set<uint64_t> g_given;
std::unordered_set<uint64_t> g_recorded;            // the players' records' entities (pre_server): joined players
std::unordered_map<uintptr_t, uint64_t> g_waiting;  // UnlockedSkillNodes address -> since (GetTickCount64)
struct ShadowWait {
    uint64_t since = 0;
    uint64_t key = 0;
    uint64_t last_seen = 0;
};
std::unordered_map<uintptr_t, ShadowWait> g_shadow_waiting;  // kiln#323: join check waiting for carried gameShadow
constexpr uint64_t kWaitMs = 10000;                 // a joined player's record (Kiln.Rules gives it a step or two after)
constexpr uint64_t kShadowWaitMs = 5000;            // carried gameShadow (local store ~40 ms; sidecar / CharOffer ~1-2 s)
constexpr uint64_t kUnmappedMs = 1000;              // a list no player is mapped to yet (the next Pre maps it)
std::atomic<uint64_t> g_cost_seq{0};      // every change of a record
std::atomic<float> g_client_factor{1.0f}; // a game client's own player, as the server said (rules channel)
std::atomic<int32_t> g_client_fixed{0};   // the server's count of that player's record
// The game's unlock handler asks Reachable (the link check), then PointsSpent + the node's price <= total (the cost
// check), then NodeSet, on one thread: Reachable notes the node and its discount, PointsSpent takes the discount off,
// NodeSet records the level as paid. docs/re/progression.md section 3; S 0xbbc60.
struct PendingUnlock {
    bool on = false;
    uint64_t key = 0;
    uint32_t node = 0;
    uint16_t discount = 0;
    bool counted = false;  // the cost check's PointsSpent took it off (once: a later sum on this thread is not the check)
};
thread_local PendingUnlock t_pending;
// Kiln's own unlock (cost_unlock with note, unlock-pricing): what the game's Reachable would have noted, for the scoped
// NodeSet of that node that follows on this thread. Ends at that NodeSet and at any shadow_scope change.
thread_local PendingUnlock t_kiln_unlock;
thread_local bool t_kiln_query = false;  // Kiln's own call of the game's functions (t_is_unlocked, t_spent) runs
struct GivenBack {  // an unlearn's discount, kept for the game's undo (it sets the level again when the respec items lack)
    bool on = false;
    uint64_t key = 0;
    uint32_t node = 0;
    uint16_t discount = 0;
};
thread_local GivenBack t_given_back;
// kiln#395: the node this thread's last NodeSet unlearned, for the connectivity check that follows it in the game's unlearn (and in
// kiln.progression's): on a tree with unseen nodes that check has to know what was taken (save_repair.h unseen_verdict).
struct Unlearned {
    uint64_t key = 0;
    uint32_t node = 0;
};
thread_local Unlearned t_unlearned;
std::atomic<bool> g_unsure_logged{false};  // one line per tree
// A note above is made by one hook for a later hook on the same thread. While the hooks are disarmed the hook that would
// take or drop it never runs, so a note older than the last disarm is stale: the first hook of a thread after a disarm
// drops it (a disarm means no shadow node and no cost record was left, so nothing it noted still holds).
std::atomic<uint64_t> g_disarms{0};
thread_local uint64_t t_notes_at = 0;
void drop_stale_notes() {
    const uint64_t d = g_disarms.load(std::memory_order_acquire);
    if (d == t_notes_at) return;
    t_notes_at = d;
    t_pending.on = false;
    t_given_back.on = false;
    t_kiln_unlock.on = false;
    t_unlearned = {};
}

uint64_t key_of(uint32_t world, KilnEntity e) { return (static_cast<uint64_t>(world) << 32) | e; }

uint64_t owner_of(const void* addr) {
    if (t_scope_key) return t_scope_key;
    const OwnersSnap* o = g_owners.get();
    if (!o) return 0;
    auto it = o->m.find(reinterpret_cast<uintptr_t>(addr));
    return it == o->m.end() ? 0 : it->second;
}

uint8_t level_of(uint64_t key, uint32_t id) {
    if (!key) return 0;
    const LevelsSnap* s = g_levels.get();
    if (!s) return 0;
    auto it = s->m.find(key);
    if (it == s->m.end()) return 0;
    auto j = it->second.find(id);
    return j == it->second.end() ? 0 : j->second;
}

std::atomic<uint64_t> g_client_key{0};
Pub<CostSnap> g_cost;

const CostEntry* cost_of(uint64_t key) {
    if (!key) return nullptr;
    const CostSnap* s = g_cost.get();
    if (!s) return nullptr;
    auto it = s->m.find(key);
    return it == s->m.end() ? nullptr : &it->second;
}

// A game client's own player in its client world: the server's factor and count (the rules channel) stand in for a
// record this game doesn't keep. Never a server-world key: a hosting game's own player has the server world's id (one
// table entry), whose record and factor are the authoritative ones (review 31.33: the host's record was cleared by
// cost_client and counted twice).
bool client_side(uint64_t key) {
    return key && (key >> 32) != KILN_WORLD_SERVER && key == g_client_key.load(std::memory_order_relaxed);
}

float factor_of(uint64_t key, const CostEntry* e) {
    if (client_side(key)) return g_client_factor.load(std::memory_order_relaxed);
    return e ? e->factor : 1.0f;
}

// Changes one player's cost entry (caller holds g_mu). f(entry&) returns whether anything changed.
template <class F>
bool cost_edit_locked(uint64_t key, F&& f) {
    const CostSnap* cur = g_cost.get();
    auto next = std::make_unique<CostSnap>(cur ? *cur : CostSnap{});
    CostEntry& e = next->m[key];
    if (!f(e)) return false;
    if (!(e.factor < 1.0f) && e.ledger.empty()) next->m.erase(key);
    const bool any = !next->m.empty() || g_client_factor.load() < 1.0f || g_client_fixed.load() != 0;
    g_cost.publish(std::move(next));
    g_cost_any.store(any, std::memory_order_release);
    sync_shadow_active_locked();
    g_cost_seq.fetch_add(1);
    return true;
}

void record_locked(uint64_t key, uint32_t node, uint8_t old_level, uint8_t new_level, uint8_t reason) {
    KilnSkillsShadowChange c{};
    c.seq = ++g_seq;
    c.world = static_cast<uint32_t>(key >> 32);
    c.entity = static_cast<KilnEntity>(key & 0xffffffffu);
    c.node = node;
    c.old_level = old_level;
    c.new_level = new_level;
    c.reason = reason;
    // change k sits at (k - 1) % 256, so the 257th takes the first's place: the oldest goes (the 257th took the 2nd's
    // place, and the ring kept the first change and only the 255 newest)
    if (g_ring.size() < 256) g_ring.push_back(c);
    else g_ring[(c.seq - 1) % 256] = c;
}

// Changes one player's levels (caller holds g_mu). f(levels&) returns whether anything changed.
template <class F>
bool edit_locked(uint64_t key, F&& f) {
    const LevelsSnap* cur = g_levels.get();
    auto next = std::make_unique<LevelsSnap>(cur ? *cur : LevelsSnap{});
    Levels& lv = next->m[key];
    if (!f(lv)) return false;
    if (lv.empty()) next->m.erase(key);
    g_levels.publish(std::move(next));
    return true;
}

// Would every taken shadow node stay linked with `without` gone? Links count through other taken shadow nodes, to roots,
// and to native nodes that `native` says are unlocked.
template <class NativeFn>
bool all_linked(const Levels& lv, const NodesSnap& ns, uint32_t without, NativeFn&& native) {
    std::vector<uint32_t> taken, work;
    for (const auto& [id, l] : lv)
        if (l && id != without) taken.push_back(id);
    std::unordered_set<uint32_t> linked;
    auto seed = [&](uint32_t id, const NodeInfo& n) {
        if (auto sgit = ns.sg.nodes.find(id); sgit != ns.sg.nodes.end() && sgit->second.has_root) return true;
        for (const auto& [src, root] : n.from)
            if (root || (!ns.m.count(src) && native(src))) return true;
        for (uint32_t dst : n.to)
            if (!ns.m.count(dst) && native(dst)) return true;
        return false;
    };
    for (uint32_t id : taken) {
        auto it = ns.m.find(id);
        if (it != ns.m.end() && seed(id, it->second)) {
            linked.insert(id);
            work.push_back(id);
        }
    }
    auto neighbours = [&](const NodeInfo& a, uint32_t b) {
        for (const auto& [src, root] : a.from)
            if (src == b) return true;
        for (uint32_t dst : a.to)
            if (dst == b) return true;
        return false;
    };
    while (!work.empty()) {
        const uint32_t cur = work.back();
        work.pop_back();
        auto ci = ns.m.find(cur);
        for (uint32_t id : taken) {
            if (linked.count(id)) continue;
            auto it = ns.m.find(id);
            if (it == ns.m.end()) continue;
            if (neighbours(it->second, cur) || (ci != ns.m.end() && neighbours(ci->second, id))) {
                linked.insert(id);
                work.push_back(id);
            }
        }
    }
    return linked.size() == taken.size();
}

void publish_owners_locked() {
    auto o = std::make_unique<OwnersSnap>();
    for (auto& [a, k] : g_server_addrs) o->m[a] = k;
    for (auto& [a, k] : g_client_addrs) o->m.emplace(a, k);
    g_owners.publish(std::move(o));
}

void sync_shadow_active_locked() {
    const bool was_server = g_shadow_active.server();
    const bool was_client = g_shadow_active.client();
    const bool any = g_any.load(std::memory_order_relaxed);
    const bool cost_any = g_cost_any.load(std::memory_order_relaxed);
    const bool cost_wait = g_cost_wait.load(std::memory_order_relaxed);
    g_shadow_active.sync(any, cost_any, cost_wait);
    bool owners_dirty = false;
    if (was_server && !g_shadow_active.server()) {
        // Active -> idle: drop stale server component addresses immediately and force a fresh scan on re-activation.
        g_server_scan_stale.store(true, std::memory_order_release);
        if (!g_server_addrs.empty()) {
            g_server_addrs.clear();
            owners_dirty = true;
        }
    }
    if (was_client && !g_shadow_active.client()) {
        // Active -> idle: drop stale client component addresses and local player key immediately.
        g_client_key.store(0, std::memory_order_release);
        if (!g_client_addrs.empty()) {
            g_client_addrs.clear();
            owners_dirty = true;
        }
    }
    if (owners_dirty) publish_owners_locked();
}

bool on_client_world_thread() {
    return g_api && g_api->size >= offsetof(KilnApi, on_world_thread) + sizeof(g_api->on_world_thread) &&
           g_api->on_world_thread && g_api->on_world_thread(KILN_WORLD_CLIENT);
}

bool on_server_tick_with_world() {
    return g_api && g_api->on_tick_thread && g_api->on_tick_thread() && g_api->server_world && g_api->server_world();
}

void refresh_activated_worlds(bool was_server, bool was_client, bool force_server = false) {
    if ((force_server || !was_server) && g_shadow_active.server() && on_server_tick_with_world()) pre_server();
    if (!was_client && g_shadow_active.client() && on_client_world_thread()) pre_client();
}

// ---- hooks (job threads: no allocation on the vanilla path) ----
void on_is_before(gf::skills::isUnlocked::BeforeEvent& ev) {
    drop_stale_notes();
    if (g_any.load(std::memory_order_relaxed)) {
        const NodesSnap* ns = g_nodes.get();
        if (ns && ns->m.count(ev.nodeId)) {
            ev.cancel(level_of(owner_of(ev.masks), ev.nodeId) > 0);
            return;
        }
    }
}

bool unlocked_any(uint32_t id, const uint8_t* ui, void* tree, const NodesSnap* ns, uint64_t key) {
    if (ns->m.count(id)) return level_of(key, id) > 0;
    const auto r = gf::skills::isUnlocked::call(g_owner, id, const_cast<uint8_t*>(ui), tree);
    return r.ok() && r.value;  // the game's own bit test (a native node: index < 256)
}

// The node's price: a shadow node's from the table, a game node's from the tree (0 when it cannot be read).
uint16_t price_of(uint32_t id, void* tree) {
    if (const NodesSnap* ns = g_nodes.get(); ns) {
        auto it = ns->m.find(id);
        if (it != ns->m.end()) return it->second.cost;
    }
    NativeNode n{};
    return g_native_node && g_native_node(id, tree, &n) ? n.cost : 0;
}

// A game node's level as PointsSpent sees it (S 0x9222f0): 0 not taken, 1 a node without levels, else the level byte at
// its levelIndex >> 5. -1: it can't be told (the record then counts all its rows, as before).
int ui_level(uint32_t id, const uint8_t* masks, const uint8_t* levels, void* tree) {
    const auto u = gf::skills::isUnlocked::call(g_owner, id, const_cast<uint8_t*>(masks), tree);
    if (!u.ok() || !u.value) return 0;
    NativeNode n{};
    if (!g_native_node || !g_native_node(id, tree, &n)) return -1;
    if (!n.max) return 1;
    if (!levels || n.level_index >= 100) return -1;
    return levels[n.level_index] >> 5;  // the game's own pointer of this very call
}

// A game node's level in an UnlockedSkillNodes list (ids at +4, level bytes at +0x804, the level in the top 3 bits;
// SkillNodeSet S 0x91fe90 writes a node without levels as level 1 and takes its id out on an unlearn). 0: not there,
// -1: unreadable.
int list_level(uint32_t id, const uint8_t* unlocked) {
    if (!g_reset_layout.slots) return -1;
    __try {
        for (uint32_t i = 0; i < g_reset_layout.slots; ++i) {
            uint32_t v;
            std::memcpy(&v, unlocked + g_reset_layout.ids + i * sizeof v, sizeof v);
            if (v == id) return unlocked[g_reset_layout.levels + i] >> 5;
        }
        return 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return -1;
    }
}

bool read_masks(const void* ui, uint64_t out[4]) {
    if (!ui) return false;
    __try {
        std::memcpy(out, ui, sizeof(uint64_t) * 4);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool read_unlocked_list(const void* unlocked, uint32_t* ids, uint8_t* levels, uint32_t cap, int* out_slots) {
    if (!unlocked || !g_reset_layout.slots || g_reset_layout.slots > cap) return false;
    __try {
        const auto* u = static_cast<const uint8_t*>(unlocked);
        std::memcpy(ids, u + g_reset_layout.ids, size_t{g_reset_layout.slots} * sizeof(uint32_t));
        std::memcpy(levels, u + g_reset_layout.levels, g_reset_layout.slots);
        *out_slots = static_cast<int>(g_reset_layout.slots);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// What an unlock of one level of `id` notes for `key` (the one rule of the game's unlock and of Kiln's own, cost_unlock):
// the discount under the player's factor. False: nothing to note (the game's price and no record of this node).
bool unlock_note(uint64_t key, uint32_t id, void* tree, PendingUnlock* out) {
    if (!key || !g_cost_any.load(std::memory_order_relaxed)) return false;
    const CostEntry* e = cost_of(key);
    const float f = factor_of(key, e);
    if (!(f < 1.0f) && !(e && e->ledger.has(id))) return false;
    *out = PendingUnlock{true, key, id, cost::discount(price_of(id, tree), f), false};
    return true;
}

void on_reach_before(gf::skills::reachable::BeforeEvent& ev) {
    // an unlearn's discount waits for the game's undo inside that same unlearn (no Reachable in it, S 0xbbab0): a new
    // unlock through the game's handler starts here, so a discount given back earlier can never ride on it
    drop_stale_notes();
    t_given_back.on = false;
    if (g_any.load(std::memory_order_relaxed)) {
        const NodesSnap* ns = g_nodes.get();
        auto it = ns ? ns->m.find(ev.nodeId) : decltype(ns->m.end()){};
        if (ns && it != ns->m.end()) {
            if (it->second.root) {
                // kiln#355: a mod's root is never taken (the game's own Reachable would say true for any type-Root node, and its
                // NodeSet would then put the root in the character's list: a mask bit past the root walk's reach)
                ev.cancel(false);
                return;
            }
            const auto* ui = static_cast<const uint8_t*>(ev.uiMasks);
            const uint64_t key = owner_of(ui);
            const uint8_t lv = level_of(key, ev.nodeId);
            bool ok = false;
            if (lv > 0) {
                ok = it->second.max > 0 && lv < it->second.max;  // the game: more levels only
            } else {
                if (auto sgit = ns->sg.nodes.find(ev.nodeId); sgit != ns->sg.nodes.end() && sgit->second.has_root) {
                    ok = true;
                }
                if (!ok) {
                    for (auto& [src, root] : it->second.from)
                        if (root || unlocked_any(src, ui, ev.tree, ns, key)) {
                            ok = true;
                            break;
                        }
                }
                if (!ok) {
                    for (uint32_t dst : it->second.to)
                        if (unlocked_any(dst, ui, ev.tree, ns, key)) {
                            ok = true;
                            break;
                        }
                }
            }
            ev.cancel(ok);
        }
    }
}

void on_reach_after(gf::skills::reachable::AfterEvent& ev) {
    drop_stale_notes();
    // kiln#323: bidirectional shadow <-> native bridges. When the game's Reachable answered false for a locked native
    // node (not already unlocked/maxed) and a linked shadow node is learned, mark it reachable while TreeConnected is on.
    if (!ev.cancelled() && !ev.unwinding() && !ev.result() && g_any.load(std::memory_order_relaxed) &&
        g_bridges_on.load(std::memory_order_acquire)) {
        const NodesSnap* ns = g_nodes.get();
        if (ns) {
            auto bit = ns->sg.native_to_shadow.find(ev.nodeId);
            if (bit != ns->sg.native_to_shadow.end()) {
                const uint64_t key = owner_of(ev.uiMasks);
                if (key) {
                    bool any_shadow = false;
                    for (uint32_t sid : bit->second) {
                        auto sit = ns->sg.nodes.find(sid);  // kiln#355: a mod's root counts as learned for every player
                        if ((sit != ns->sg.nodes.end() && sit->second.root) || level_of(key, sid) > 0) {
                            any_shadow = true;
                            break;
                        }
                    }
                    if (any_shadow) {
                        const auto u = gf::skills::isUnlocked::call(g_owner, ev.nodeId, const_cast<void*>(ev.uiMasks), ev.tree);
                        if (u.ok() && !u.value) ev.set_result(true);
                    }
                }
            }
        }
    }
    if (!g_cost_any.load(std::memory_order_relaxed)) return;
    t_pending.on = false;
    // only the game's own unlock handler (Reachable's one call site): never Kiln's queries (t_is_unlocked) or its scoped
    // calls (kiln.progression: its plan on scratch copies, its own unlock, which notes through cost_unlock instead)
    if (!ev.result() || t_scope_key || t_kiln_query) return;
    PendingUnlock p;
    if (unlock_note(owner_of(ev.uiMasks), ev.nodeId, ev.tree, &p)) t_pending = p;
}

// kiln#323: combined native + shadow connectivity for the game's TreeConnected(ui, tree) (unlearn and LoginCheck).
// Inside LoginCheck (t_native_only == true), only checks that every unlocked native node is reached (allowing paths
// through rooted unlocked shadow bridges) so an orphaned shadow entry in carried data can never wipe a valid native tree.
// Outside LoginCheck (unlearn), checks both native and shadow nodes so unlearning a bridge or anchor cannot strand either.
// What both hooks need; false: Kiln has nothing to add to the game's own check.
struct ConnView {
    uint64_t key = 0;
    const NodesSnap* ns = nullptr;
    const repair::Graph* ng = nullptr;
    const Levels* lv = nullptr;
    uint64_t masks[4] = {};
    bool unlocked(uint32_t sid) const {
        auto j = lv->find(sid);
        return j != lv->end() && j->second > 0;
    }
};
bool conn_view(const void* ui, ConnView* v) {
    if (!g_any.load(std::memory_order_relaxed) || !g_bridges_on.load(std::memory_order_acquire)) return false;
    v->key = owner_of(ui);
    if (!v->key) return false;  // scratch copy with no player (e.g. GameTree.Simulate): native-only check
    v->ns = g_nodes.get();
    v->ng = g_native_graph.get();
    if (!v->ns || !v->ng || v->ng->nodes.empty()) return false;
    static const Levels kNoLevels;
    v->lv = &kNoLevels;
    if (const LevelsSnap* ls = g_levels.get()) {
        auto lit = ls->m.find(v->key);
        if (lit != ls->m.end()) v->lv = &lit->second;
    }
    // no shadow nodes unlocked: the native-only check is exact, unless a mod's root (always learned) bridges to a game node (kiln#355)
    if (v->lv->empty() && !v->ns->sg.root_bridges) return false;
    return read_masks(ui, v->masks);
}

void on_tree_connected_before(gf::skills::treeConnected::BeforeEvent& ev) {
    drop_stale_notes();
    ConnView v;
    if (!conn_view(ev.ui, &v)) return;
    if (v.ng->unseen) return;  // kiln#395: the check itself answers first (on_tree_connected_after)
    ev.cancel(repair::masks_connected(*v.ng, &v.ns->sg, true, v.masks, [&](uint32_t sid) { return v.unlocked(sid); },
                                      /*check_shadow_nodes=*/!t_native_only));
}

// kiln#395: a game tree another mod made bigger than 256 nodes. Which nodes past position 255 a character has learned only that mod
// knows, so its check (or the game's) runs, and Kiln changes the answer only for what its own shadow nodes explain.
void on_tree_connected_after(gf::skills::treeConnected::AfterEvent& ev) {
    drop_stale_notes();
    const Unlearned un = std::exchange(t_unlearned, Unlearned{});
    if (ev.cancelled() || ev.unwinding()) return;
    ConnView v;
    if (!conn_view(ev.ui, &v) || !v.ng->unseen) return;
    switch (repair::unseen_verdict(*v.ng, v.ns->sg, v.masks, [&](uint32_t sid) { return v.unlocked(sid); }, ev.result(),
                                   /*join=*/t_native_only, un.key == v.key ? un.node : 0)) {
        case repair::Unseen::kKeep: break;
        case repair::Unseen::kYes: ev.set_result(true); break;
        case repair::Unseen::kNo: ev.set_result(false); break;
        case repair::Unseen::kUnsure:
            if (!g_unsure_logged.exchange(true, std::memory_order_relaxed))
                logf(KILN_LOG_INFO, "skills: unlearning node 0x%08x was refused: a game node past position 255 may hang on it, and which "
                     "of those a character has learned only the mod that added them knows (said once)", un.node);
            break;
    }
}

struct NodeSetFrame {
    uint32_t node_id = 0;
    void* unlocked = nullptr;
    bool unlock = false;
    void* tree = nullptr;
    bool shadow_handled = false;
    PendingUnlock p;
    GivenBack g;
    PendingUnlock k;
    uint64_t key = 0;
    bool scoped = false;
};
struct NodeSetStack {
    static constexpr size_t kCap = 16;
    NodeSetFrame frames[kCap];
    size_t depth = 0;
};
thread_local NodeSetStack t_node_set;

void on_set_before(gf::skills::nodeSet::BeforeEvent& ev) {
    drop_stale_notes();
    // what this thread noted is for this NodeSet only, whatever happens to it
    NodeSetFrame f{};
    f.node_id = ev.nodeId;
    f.unlocked = ev.unlocked;
    f.unlock = ev.unlock;
    f.tree = ev.tree;
    f.p = t_pending;
    f.g = t_given_back;
    f.k = t_kiln_unlock;
    t_pending.on = false;
    t_given_back.on = false;
    t_kiln_unlock.on = false;
    t_unlearned = {};
    // Attribution belongs to this invocation, like the consumed note: a downstream hook may re-enter a scoped query
    // before the game's setter returns. Its scope changes must not lose this unlock's already-checked discount.
    f.key = owner_of(ev.unlocked);
    f.scoped = t_scope_key != 0;

    if (g_any.load(std::memory_order_relaxed)) {
        const NodesSnap* ns = g_nodes.get();
        auto it = ns ? ns->m.find(ev.nodeId) : decltype(ns->m.end()){};
        if (ns && it != ns->m.end()) {
            f.shadow_handled = true;
            if (t_node_set.depth < NodeSetStack::kCap) t_node_set.frames[t_node_set.depth++] = f;
            const uint64_t key = f.key;
            if (!key || it->second.root) {  // kiln#355: a mod's root is never taken (nor in UnlockedSkillNodes)
                ev.cancel(false);  // a scratch list: a shadow node cannot go into UnlockedSkillNodes
                return;
            }
            // Read native list before taking g_mu (never run SEH under a lock).
            uint32_t list_ids[256];
            uint8_t list_levels[256];
            int list_slots = 0;
            const bool bridges = g_bridges_on.load(std::memory_order_acquire);
            const repair::Graph* ng = g_native_graph.get();
            const bool have_list = !ev.unlock && ng && !ng->nodes.empty() &&
                                   read_unlocked_list(ev.unlocked, list_ids, list_levels, 256, &list_slots);
            const uint8_t max = it->second.max;
            bool ok = false;
            std::lock_guard lock(g_mu);
            edit_locked(key, [&](Levels& lv) {
                const uint8_t cur = lv.count(ev.nodeId) ? lv[ev.nodeId] : 0;
                uint8_t nl = cur;
                if (ev.unlock) {
                    if (max == 0 ? cur >= 1 : cur >= max) return false;
                    nl = static_cast<uint8_t>(cur + 1);
                } else {
                    if (cur == 0) return false;
                    nl = static_cast<uint8_t>(cur - 1);
                    if (nl == 0) {
                        if (have_list) {
                            auto shadow_without = [&](uint32_t sid) {
                                if (sid == ev.nodeId) return false;
                                auto j = lv.find(sid);
                                return j != lv.end() && j->second > 0;
                            };
                            if (!repair::list_connected(*ng, &ns->sg, bridges, list_ids, list_levels, list_slots,
                                                        shadow_without, /*check_shadow_nodes=*/true))
                                return false;
                        } else if (!all_linked(lv, *ns, ev.nodeId, [](uint32_t) { return true; })) {
                            return false;
                        }
                    }
                }
                if (nl) lv[ev.nodeId] = nl;
                else lv.erase(ev.nodeId);
                record_locked(key, ev.nodeId, cur, nl, KILN_SKILLS_SHADOW_GAME);
                ok = true;
                return true;
            });
            ev.cancel(ok);
            return;
        }
    }
    if (t_node_set.depth < NodeSetStack::kCap) t_node_set.frames[t_node_set.depth++] = f;
}

void on_set_after(gf::skills::nodeSet::AfterEvent& ev) {
    drop_stale_notes();  // before the undo note below (its BEFORE moved this thread's notes into the frame already)
    if (t_node_set.depth == 0) return;
    const NodeSetFrame& top = t_node_set.frames[t_node_set.depth - 1];
    if (top.node_id != ev.nodeId || top.unlocked != ev.unlocked || top.unlock != ev.unlock || top.tree != ev.tree) return;
    NodeSetFrame f = top;
    --t_node_set.depth;
    if (!ev.unlock && ev.result() && (!ev.cancelled() || f.shadow_handled)) t_unlearned = {f.key, ev.nodeId};
    if ((ev.cancelled() && !f.shadow_handled) || !ev.result() || !g_cost_any.load(std::memory_order_relaxed)) return;
    const uint64_t key = f.key;
    if (f.scoped) {
        // kiln.progression's scoped calls write no record (its plan's scratch copy, a forced unlock, its lock), except
        // its own unlock that cost_unlock noted: recorded exactly as the game's unlock records the level it let through
        if (!ev.unlock || !(f.k.on && f.k.key == key && f.k.node == ev.nodeId)) return;
        f.p = f.k;
    }
    if (!key) return;
    // the node's level now: the record's rows follow it (a row per level), so rows left by a reset or an unlearn the
    // hooks never saw (another world, a solo game) are replaced, never added to
    const NodesSnap* ns = g_nodes.get();
    const int level = ns && ns->m.count(ev.nodeId) ? level_of(key, ev.nodeId)
                                                   : list_level(ev.nodeId, static_cast<const uint8_t*>(ev.unlocked));
    bool cost_changed = false;
    {
        std::lock_guard lock(g_mu);
        if (ev.unlock) {
            uint16_t d = 0;
            bool noted = false;
            if (f.p.on && f.p.key == key && f.p.node == ev.nodeId) d = f.p.discount, noted = true;        // the unlock the cost check let through
            else if (f.g.on && f.g.key == key && f.g.node == ev.nodeId) d = f.g.discount, noted = true;   // the game undoing an unlearn
            cost_changed = cost_edit_locked(key, [&](CostEntry& e) {
                // Kiln's own NodeSet (no Reachable before it) pays the game's price: kept as 0 for a node in the record only
                if (!noted && !e.ledger.has(ev.nodeId)) return false;
                e.ledger.taken(ev.nodeId, d, level);
                return true;
            });
        } else {
            uint16_t d = 0;
            if (cost_edit_locked(key, [&](CostEntry& e) {
                    if (!e.ledger.has(ev.nodeId)) return false;
                    d = e.ledger.given_back(ev.nodeId, level);
                    return true;
                })) {
                t_given_back = GivenBack{true, key, ev.nodeId, d};
                cost_changed = true;
            }
        }
    }
    if (cost_changed) sync_shadow_hooks();
}

// The record's discounts of the levels a player has taken now (masks and levels: their PlayerSkillsUi); inside the
// game's join check, game nodes only (it judges the native tree).
int64_t counted_for(uint64_t key, const CostEntry* e, const uint8_t* masks, const uint8_t* levels, void* tree) {
    if (!e) return 0;
    const NodesSnap* ns = g_nodes.get();
    return e->ledger.counted([&](uint32_t id) -> int64_t {
        if (ns && ns->m.count(id)) return t_native_only ? -1 : level_of(key, id);
        const int l = ui_level(id, masks, levels, tree);
        return l < 0 ? 255 : l;
    });
}

void on_spent_after(gf::skills::pointsSpent::AfterEvent& ev) {
    drop_stale_notes();
    if (ev.cancelled()) return;
    const auto* masks = static_cast<const uint8_t*>(ev.uiMasks);
    const auto* levels = static_cast<const uint8_t*>(ev.uiLevels);
    int32_t r = ev.result();
    if (g_any.load(std::memory_order_relaxed) && !t_native_only) {
        const uint64_t key = owner_of(masks);
        const NodesSnap* ns = key ? g_nodes.get() : nullptr;
        const LevelsSnap* ls = ns ? g_levels.get() : nullptr;
        if (ls) {
            if (auto it = ls->m.find(key); it != ls->m.end()) {
                for (auto& [id, lv] : it->second) {
                    auto n = ns->m.find(id);
                    if (n == ns->m.end()) continue;
                    r += n->second.max ? static_cast<int32_t>(lv) * n->second.cost : n->second.cost;
                }
            }
        }
    }
    if (g_cost_any.load(std::memory_order_relaxed)) {
        const uint64_t key = owner_of(masks);
        if (key) {
            const int64_t counted = counted_for(key, cost_of(key), masks, levels, ev.tree);
            const int64_t fixed = client_side(key) && !t_native_only ? g_client_fixed.load(std::memory_order_relaxed) : 0;
            int64_t pending = 0;
            if (t_pending.on && !t_pending.counted && t_pending.key == key && !t_native_only && !t_kiln_query && !t_scope_key) {
                pending = t_pending.discount;
                t_pending.counted = true;
            }
            r = cost::spent(r, counted, fixed, pending);
        }
    }
    ev.set_result(r);
}

// SEH part of the reset hook: the unlocked list before / after.
bool copy_list(uint8_t* iter, uint8_t* out, uint8_t** unlocked) {
    if (!g_reset_layout.slots) return false;
    __try {
        *unlocked = *reinterpret_cast<uint8_t**>(iter + L_unlocked);
        if (!*unlocked) return false;
        const size_t ids = size_t{g_reset_layout.slots} * sizeof(uint32_t);
        std::memcpy(out, *unlocked + g_reset_layout.ids, ids);
        std::memcpy(out + ids, *unlocked + g_reset_layout.levels, g_reset_layout.slots);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

int saved_node_count(uint8_t* iter) {
    if (!g_reset_layout.slots) return -1;
    __try {
        const auto* u = *reinterpret_cast<uint8_t* const*>(iter + L_unlocked);
        if (!u) return -1;
        int count = 0;
        for (uint32_t i = 0; i < g_reset_layout.slots; ++i) {
            uint32_t id = 0;
            std::memcpy(&id, u + g_reset_layout.ids + size_t{i} * sizeof id, sizeof id);
            if (diagnostic::unlocked_slot(id, u[g_reset_layout.levels + i])) ++count;
        }
        return count;
    } __except (EXCEPTION_EXECUTE_HANDLER) { return -1; }
}

struct ResetFrame {
    void* iter = nullptr;
    bool paid = false;
    int before_saved = -1;
    bool check_any = false;
    bool check_cost = false;
    bool have = false;
    uint8_t* u = nullptr;
    std::vector<uint8_t> before;
};
thread_local std::vector<ResetFrame> t_reset;

void on_reset_before(gf::skills::reset::BeforeEvent& ev) {
    auto* iter = static_cast<uint8_t*>(ev.iter);
    // a pending unlock's discount belongs to the unlock's cost check only, never to a respec's price
    drop_stale_notes();
    t_pending.on = false;
    ResetFrame f;
    f.iter = ev.iter;
    f.paid = ev.paid;
    f.before_saved = ev.paid ? -1 : saved_node_count(iter);
    f.check_any = g_any.load(std::memory_order_relaxed);
    f.check_cost = g_cost_any.load(std::memory_order_relaxed);
    if (f.check_any || f.check_cost) {
        const size_t bytes = size_t{g_reset_layout.slots} * (sizeof(uint32_t) + sizeof(uint8_t));
        f.before.resize(bytes);
        f.have = copy_list(iter, f.before.data(), &f.u);
    }
    t_reset.push_back(std::move(f));
}

void on_reset_after(gf::skills::reset::AfterEvent& ev) {
    if (t_reset.empty()) return;
    if (t_reset.back().iter != ev.iter || t_reset.back().paid != ev.paid) return;
    ResetFrame f = std::move(t_reset.back());
    t_reset.pop_back();
    if (ev.cancelled()) return;
    auto* iter = static_cast<uint8_t*>(ev.iter);
    if (f.have && (f.check_any || f.check_cost)) {
        const size_t bytes = f.before.size();
        std::vector<uint8_t> after(bytes);
        uint8_t* u2 = nullptr;
        if (copy_list(iter, after.data(), &u2) && u2 == f.u) {
            const bool changed = std::memcmp(f.before.data(), after.data(), bytes) != 0;
            const uint64_t key = owner_of(f.u);
            if (f.check_any && key) {
                // done: the list changed, or there was no game node unlocked (nothing to pay for, nothing to change)
                bool any = false;
                for (uint32_t i = 0; i < g_reset_layout.slots && !any; ++i) {
                    uint32_t id;
                    std::memcpy(&id, f.before.data() + i * sizeof id, sizeof id);
                    any = diagnostic::unlocked_slot(id, f.before[size_t{g_reset_layout.slots} * sizeof(uint32_t) + i]);
                }
                if (changed || !any) {
                    std::lock_guard lock(g_mu);
                    edit_locked(key, [&](Levels& lv) {
                        if (lv.empty()) return false;
                        const uint8_t reason = ev.paid ? KILN_SKILLS_SHADOW_RESET : KILN_SKILLS_SHADOW_LOGIN;
                        for (auto& [id, l] : lv) record_locked(key, id, l, 0, reason);
                        lv.clear();
                        return true;
                    });
                }
            }
            if (f.check_cost && changed && key) {
                // a respec, or the join check's free reset: nothing is taken any more, so nothing was paid either
                bool cost_changed = false;
                {
                    std::lock_guard lock(g_mu);
                    cost_changed = cost_edit_locked(key, [](CostEntry& e) {
                        if (e.ledger.empty()) return false;
                        e.ledger.clear();
                        return true;
                    });
                }
                if (cost_changed) sync_shadow_hooks();
            }
        }
    }
    if (diagnostic::reset_cleared(f.before_saved, ev.paid ? -1 : saved_node_count(iter)))
        logf(KILN_LOG_WARN, "skills: observed a free reset: %d unlocked native node(s) cleared", f.before_saved);
}

// ---- client: the screen's records ----
bool write_records(uintptr_t play, const uint32_t* order, size_t count, uint64_t key) {
    const auto layout = records::resolve_writer(g_api);
    if (!layout.ok()) return false;  // no write, and no change to shadow hooks or the read-only client view
    __try {
        const uint64_t cap = *reinterpret_cast<const uint64_t*>(play + layout.map.cap);
        const uint64_t* bits = *reinterpret_cast<const uint64_t* const*>(play + layout.map.bits);
        const uint32_t* keys = *reinterpret_cast<const uint32_t* const*>(play + layout.map.keys);
        uint8_t* vals = *reinterpret_cast<uint8_t* const*>(play + layout.map.values);
        if (!cap || (cap & (cap - 1)) || !bits || !keys || !vals) return false;
        for (size_t i = 0; i < count; ++i) {
            const uint32_t id = order[i];
            uint64_t slot = id & (cap - 1);
            for (uint64_t n = 0; n < cap && ((bits[slot >> 6] >> (slot & 63)) & 1); ++n) {
                if (keys[slot] == id) {
                    uint8_t* rec = vals + slot * static_cast<uint64_t>(layout.size);
                    const uint8_t lv = level_of(key, id);
                    rec[layout.level] = lv;
                    rec[layout.low] = 0;
                    rec[layout.unlocked] = lv > 0 ? 1 : 0;
                    break;
                }
                slot = (slot + 1) & (cap - 1);
            }
        }
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

std::atomic<bool> g_ui_fault{false};

void on_ui_after(gf::skills::treeUi::AfterEvent&) {
    if (!g_any.load(std::memory_order_relaxed) || g_ui_fault.load(std::memory_order_relaxed)) return;
    const uintptr_t w = g_api->world(KILN_WORLD_CLIENT);
    if (!w) return;
    const uintptr_t play = g_api->singleton(w, kstr("G38UiPlayData"));
    const NodesSnap* ns = g_nodes.get();
    if (!play || !ns) return;
    if (!write_records(play, ns->order.data(), ns->order.size(), g_client_key.load())) {
        g_ui_fault = true;
        const auto layout = records::resolve_writer(g_api);
        logf(KILN_LOG_WARN, "skills: the skill-tree screen's records did not write: %s; shadow nodes show as locked there",
             layout.ok() ? "the record copy faulted" : layout.why);
    }
}

bool check_sub(const gf::Subscription& s, const char* what) {
    if (!s.ok()) logf(KILN_LOG_WARN, "skills: the %s hook did not install", what);
    return s.ok();
}

// Subscriptions live on the heap so static destructors never race process teardown.
struct ShadowSubs {
    gf::Subscription is_before;
    gf::Subscription set_after;
    gf::Subscription set_before;
    gf::Subscription reach_after;
    gf::Subscription reach_before;
    gf::Subscription spent_after;
    gf::Subscription reset_after;
    gf::Subscription reset_before;
    gf::Subscription conn_after;  // only on a tree with unseen nodes (kiln#395)
    gf::Subscription conn_before;
    gf::Subscription ui_after;
};
ShadowSubs& subs() {
    static auto* s = new ShadowSubs;
    return *s;
}
std::mutex g_subs_mu;
std::atomic<bool> g_lazy_hooks_ready{false};
// A build that plans shadow nodes holds the hooks armed from before the build until set_tree publishes its nodes, so
// no tree with shadow nodes is served before the hooks are known to be in (g_subs_mu).
bool g_tree_hold = false;
// Kiln switched a shadow subscription off after a fault (kiln_gate_functions.h, "Faults": for good). The hooks are then
// never armed or disarmed again, as when they were installed once at boot: what survived keeps running for the tree
// already served, and the level is 0 so the next build places no shadow nodes.
std::atomic<bool> g_faulted{false};

void on_sub_disabled(KilnHandle) {
    if (g_faulted.exchange(true, std::memory_order_seq_cst)) return;
    g_why.store("a shadow hook faulted and Kiln switched it off: nodes past the game's caps are refused",
                std::memory_order_release);
    g_level.store(0, std::memory_order_release);
    g_bridges_on.store(false, std::memory_order_seq_cst);
    logf(KILN_LOG_WARN, "skills: a shadow hook faulted and was switched off; the shadow table is off until restart");
}

void on_conn_disabled(KilnHandle) {
    if (g_conn_faulted.exchange(true, std::memory_order_seq_cst)) return;
    g_bridges_on.store(false, std::memory_order_seq_cst);
    logf(KILN_LOG_WARN, "skills: the TreeConnected hook faulted and was switched off; shadow-to-native bridges are one-way until restart");
}

void disarm_shadow_subs_locked(ShadowSubs& s) {
    if (s.is_before) g_disarms.fetch_add(1, std::memory_order_acq_rel);  // the threads' notes are stale from here
    // Unsubscribe before before after on every paired hook.
    s.ui_after.reset();
    g_bridges_on.store(false, std::memory_order_release);
    s.conn_before.reset();
    s.conn_after.reset();
    s.reset_before.reset();
    s.reset_after.reset();
    s.spent_after.reset();
    s.reach_before.reset();
    s.reach_after.reset();
    s.set_before.reset();
    s.set_after.reset();
    s.is_before.reset();
}

void sync_shadow_hooks_locked() {
    if (!g_lazy_hooks_ready.load(std::memory_order_acquire) || g_faulted.load(std::memory_order_acquire)) return;
    ShadowSubs& s = subs();
    const uint32_t lvl = g_level.load(std::memory_order_acquire);
    const bool want_any = g_any.load(std::memory_order_acquire) || g_tree_hold;
    const bool want_cost = g_cost_any.load(std::memory_order_acquire);
    const bool want_core = lvl >= 1 && (want_any || want_cost);
    const bool want_conn = want_core && want_any && g_bridges_sym.load(std::memory_order_acquire) &&
                           !g_conn_faulted.load(std::memory_order_acquire);
    const bool want_ui = lvl >= 2 && want_any;

    if (!want_core) {
        if (s.is_before || s.conn_before || s.ui_after) disarm_shadow_subs_locked(s);
        return;
    }

    if (!s.is_before) {
        // Subscribe after before before on every paired hook.
        gf::Subscription s_is = gf::skills::isUnlocked::before(g_owner, &on_is_before, 0, 0, "skills/IsUnlocked", &on_sub_disabled);
        gf::Subscription s_set_a, s_set_b, s_reach_a, s_reach_b, s_spent, s_reset_a, s_reset_b;
        bool ok = check_sub(s_is, "IsUnlocked");
        if (ok) {
            s_set_a = gf::skills::nodeSet::after(g_owner, &on_set_after, 0, 0, "skills/NodeSet", &on_sub_disabled);
            s_set_b = s_set_a.ok() ? gf::skills::nodeSet::before(g_owner, &on_set_before, 0, 0, "skills/NodeSet", &on_sub_disabled)
                                   : gf::Subscription{};
            ok = check_sub(s_set_a, "NodeSet") && check_sub(s_set_b, "NodeSet");
        }
        if (ok) {
            s_reach_a = gf::skills::reachable::after(g_owner, &on_reach_after, 0, 0, "skills/Reachable", &on_sub_disabled);
            s_reach_b = s_reach_a.ok() ? gf::skills::reachable::before(g_owner, &on_reach_before, 0, 0, "skills/Reachable", &on_sub_disabled)
                                       : gf::Subscription{};
            ok = check_sub(s_reach_a, "Reachable") && check_sub(s_reach_b, "Reachable");
        }
        if (ok) {
            s_spent = gf::skills::pointsSpent::after(g_owner, &on_spent_after, 0, 0, "skills/PointsSpent", &on_sub_disabled);
            ok = check_sub(s_spent, "PointsSpent");
        }
        if (ok) {
            s_reset_a = gf::skills::reset::after(g_owner, &on_reset_after, 0, 0, "skills/Reset", &on_sub_disabled);
            s_reset_b = s_reset_a.ok() ? gf::skills::reset::before(g_owner, &on_reset_before, 0, 0, "skills/Reset", &on_sub_disabled)
                                       : gf::Subscription{};
            ok = check_sub(s_reset_a, "Reset") && check_sub(s_reset_b, "Reset");
        }
        if (!ok) {
            // all or nothing: roll back before before after
            s_reset_b.reset();
            s_reset_a.reset();
            s_spent.reset();
            s_reach_b.reset();
            s_reach_a.reset();
            s_set_b.reset();
            s_set_a.reset();
            s_is.reset();
            g_why = "a shadow hook did not install: nodes past the game's caps are refused";
            g_level.store(0, std::memory_order_release);
            return;
        }
        s.is_before = std::move(s_is);
        s.set_after = std::move(s_set_a);
        s.set_before = std::move(s_set_b);
        s.reach_after = std::move(s_reach_a);
        s.reach_before = std::move(s_reach_b);
        s.spent_after = std::move(s_spent);
        s.reset_after = std::move(s_reset_a);
        s.reset_before = std::move(s_reset_b);
    }

    if (want_ui && !s.ui_after) {
        s.ui_after = gf::skills::treeUi::after(g_owner, &on_ui_after, 0, 0, "skills/TreeUi", &on_sub_disabled);
        if (!check_sub(s.ui_after, "skill-tree screen")) {
            disarm_shadow_subs_locked(s);
            g_why = "the skill-tree screen hook (feature skills.shadow_ui) is off: nodes past the game's caps are hidden on this client";
            g_level.store(0, std::memory_order_release);
            return;
        }
    } else if (!want_ui && s.ui_after) {
        s.ui_after.reset();
    }

    // kiln#323: optional TreeConnected hook for bidirectional shadow <-> native bridges. Fails soft without disabling
    // the shadow table: when unavailable, bridges stay one-way (native -> shadow) on both server and client UI.
    if (want_conn && !s.conn_before) {
        s.conn_before = gf::skills::treeConnected::before(g_owner, &on_tree_connected_before, 0, 0,
                                                          "skills/TreeConnected", &on_conn_disabled);
        if (s.conn_before.ok()) {
            // Dekker store-then-recheck with seq_cst against on_conn_disabled / on_sub_disabled so a concurrent
            // fault callback can never have its g_bridges_on = false overwritten by a delayed store(true).
            g_bridges_on.store(true, std::memory_order_seq_cst);
            if (g_conn_faulted.load(std::memory_order_seq_cst) || g_faulted.load(std::memory_order_seq_cst)) {
                g_bridges_on.store(false, std::memory_order_seq_cst);
                s.conn_before.reset();
            }
        } else {
            g_bridges_on.store(false, std::memory_order_release);
            logf(KILN_LOG_WARN, "skills: the TreeConnected hook did not install; shadow-to-native bridges are one-way (native -> shadow only)");
        }
    } else if (!want_conn) {
        g_bridges_on.store(false, std::memory_order_release);
        if (s.conn_before) s.conn_before.reset();
    }
    // kiln#395: on a tree with unseen nodes Kiln adds to the check's own answer instead of giving one. Without this half the
    // bridges are one-way there, as without the hook.
    const repair::Graph* ng = g_native_graph.get();
    const bool want_after = s.conn_before && ng && ng->unseen;
    if (want_after && !s.conn_after) {
        s.conn_after = gf::skills::treeConnected::after(g_owner, &on_tree_connected_after, 0, 0,
                                                        "skills/TreeConnected", &on_conn_disabled);
        if (!s.conn_after.ok()) {
            g_bridges_on.store(false, std::memory_order_release);
            s.conn_before.reset();
            logf(KILN_LOG_WARN, "skills: the TreeConnected hook did not install; shadow-to-native bridges are one-way (native -> shadow only)");
        }
    } else if (!want_after && s.conn_after) {
        s.conn_after.reset();
    }
}

void sync_shadow_hooks() {
    std::lock_guard lock(g_subs_mu);
    sync_shadow_hooks_locked();
}

}  // namespace

bool init(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
    {
        std::lock_guard lock(g_subs_mu);
        disarm_shadow_subs_locked(subs());
        g_tree_hold = false;
    }
    {
        std::lock_guard lock(g_mu);
        sync_shadow_active_locked();
    }
    g_lazy_hooks_ready.store(false, std::memory_order_release);
    g_faulted.store(false, std::memory_order_release);
    g_conn_faulted.store(false, std::memory_order_release);
    g_bridges_on.store(false, std::memory_order_release);
    g_bridges_sym.store(false, std::memory_order_release);
    g_remote_bridges.store(-1, std::memory_order_release);
    g_level.store(0, std::memory_order_release);
    g_why.store("", std::memory_order_release);
    int64_t v = 0;
    if (api->constant(kstr("skills/login.unlocked"), &v) == KILN_OK) L_unlocked = v;
    const bool syms = api->feature(kstr("skills.shadow")) && gf::skills::isUnlocked::is_resolved() &&
                      gf::skills::nodeSet::is_resolved() && gf::skills::reachable::is_resolved() &&
                      gf::skills::pointsSpent::is_resolved() && gf::skills::reset::is_resolved();
    if (!syms) {
        g_why = "feature skills.shadow is off on this build: nodes past the game's caps are refused";
        return false;
    }
    g_bridges_sym.store(api->feature(kstr("skills.functions")) && gf::skills::treeConnected::is_resolved(),
                        std::memory_order_release);
    uint32_t lvl = 1;
    g_has_get_component = gf::world::getComponent::is_resolved();
    if (api->side() == KILN_SIDE_CLIENT) {
        int64_t rec = 0, masks = 0, rs = 0;
        if (api->feature(kstr("skills.shadow_ui")) && gf::skills::treeUi::is_resolved() &&
            api->constant(kstr("skills/ui.records"), &rec) == KILN_OK && api->constant(kstr("skills/ui.masks"), &masks) == KILN_OK &&
            g_has_get_component) {
            L_records = rec;
            L_masks = masks;
            if (api->constant(kstr("skills/ui.record_size"), &rs) == KILN_OK && rs > 0x43) L_record = rs;
            lvl = 2;
        } else {
            g_why = "the skill-tree screen hook (feature skills.shadow_ui) is off: nodes past the game's caps are hidden on this client";
            return false;
        }
    }
    g_level.store(lvl, std::memory_order_release);
    g_lazy_hooks_ready.store(true, std::memory_order_release);
    // Hooks remain disarmed while g_any == false && g_cost_any == false; sync_shadow_hooks() arms them on demand.
    sync_shadow_hooks();
    return g_level.load(std::memory_order_acquire) >= lvl;
}

void ready() {
    const auto* types = static_cast<const KilnTypesApi*>(g_api->service(kstr(KILN_TYPES_SERVICE), 1));
    const std::string reset_why = request::detail::unlocked(types, &g_reset_layout);
    if (!reset_why.empty()) logf(KILN_LOG_WARN, "skills: native unlock levels and reset observation unavailable: %s", reset_why.c_str());
    W = static_cast<const KilnWorldApi*>(g_api->service(kstr(KILN_WORLD_SERVICE), 1));
    C = static_cast<const KilnClientApi*>(g_api->service(kstr("kiln.client"), 1));
    P = static_cast<const KilnPlayersApi*>(g_api->service(kstr(KILN_PLAYERS_SERVICE), KILN_PLAYERS_VERSION));
    if (P && (P->header.size < sizeof(KilnPlayersApi) || !P->raw_slot)) P = nullptr;
}

uint32_t level() { return g_level.load(); }
std::string why_off() { return g_why.load(std::memory_order_acquire); }

bool prepare_tree() {
    std::lock_guard lock(g_subs_mu);
    g_tree_hold = true;
    sync_shadow_hooks_locked();  // arms as if the tree had shadow nodes; a failure sets the level to 0
    return g_level.load(std::memory_order_acquire) >= (g_api && g_api->side() == KILN_SIDE_CLIENT ? 2u : 1u);
}
void native_costs_only(bool on) {
    t_native_only = on;
    t_pending.on = false;  // the join check is no unlock
}

void set_tree(const std::vector<ShadowNode>& nodes, const std::vector<RepairNode>& native_nodes) {
    auto ng = std::make_unique<repair::Graph>(repair::make_graph(native_nodes));
    auto ns = std::make_unique<NodesSnap>();
    for (const ShadowNode& s : nodes) {
        NodeInfo& n = ns->m[s.id];
        n.cost = s.cost;
        n.max = s.max_level;
        n.from = s.from;
        n.to = s.to;
        n.root = s.root;
        ns->order.push_back(s.id);
    }
    ns->sg = repair::make_shadow_graph(nodes, ng->nodes.empty() ? nullptr : ng.get());
    bool was_server = false;
    bool was_client = false;
    const bool has_shadow = !ns->m.empty();
    {
        std::lock_guard lock(g_mu);
        was_server = g_shadow_active.server();
        was_client = g_shadow_active.client();
        if (!has_shadow) g_any.store(false, std::memory_order_release);
        g_unsure_logged.store(false, std::memory_order_relaxed);
        g_native_graph.publish(std::move(ng));
        g_nodes.publish(std::move(ns));
        if (has_shadow) g_any.store(true, std::memory_order_release);
        sync_shadow_active_locked();
    }
    {
        std::lock_guard lock(g_subs_mu);
        g_tree_hold = false;  // the nodes are published: g_any holds the hooks from here
        sync_shadow_hooks_locked();
    }
    refresh_activated_worlds(was_server, was_client);
}

bool bridges_enabled() { return g_bridges_on.load(std::memory_order_acquire); }

bool shadow_to_native_blocked() {
    if (!g_any.load(std::memory_order_acquire)) return false;
    const int32_t remote = g_remote_bridges.load(std::memory_order_acquire);
    if (remote >= 0) return remote == 0;
    return !g_bridges_on.load(std::memory_order_acquire);
}

void client_world_stopping() { g_remote_bridges.store(-1, std::memory_order_release); }

KilnResult t_bridge_state(int32_t set_remote, int32_t* out_active) {
    if (set_remote > 2) return KILN_ERR_INVALID_ARGUMENT;
    if (set_remote == 0 || set_remote == 1) g_remote_bridges.store(set_remote, std::memory_order_release);
    else if (set_remote == 2) g_remote_bridges.store(-1, std::memory_order_release);
    if (out_active) *out_active = g_bridges_on.load(std::memory_order_acquire) ? 1 : 0;
    return KILN_OK;
}

namespace {
bool repair_plan_for_key(uint64_t key, const uint32_t* ids, const uint8_t* levels, int slots, repair::Plan* out, bool unseen_learned = true) {
    if (!out) return false;
    const repair::Graph* ng = g_native_graph.get();
    if (!ng || ng->nodes.empty()) return false;
    const bool bridges = g_any.load(std::memory_order_acquire) && g_bridges_on.load(std::memory_order_acquire);
    const NodesSnap* ns = bridges ? g_nodes.get() : nullptr;
    const LevelsSnap* ls = (bridges && key) ? g_levels.get() : nullptr;
    const Levels* lv = nullptr;
    if (ls) {
        auto it = ls->m.find(key);
        if (it != ls->m.end()) lv = &it->second;
    }
    auto shadow_unlocked = [&](uint32_t sid) {
        if (!lv) return false;
        auto it = lv->find(sid);
        return it != lv->end() && it->second > 0;
    };
    *out = repair::plan_combined(*ng, ns ? &ns->sg : nullptr, bridges, shadow_unlocked, ids, levels, slots, unseen_learned);
    return true;
}
}  // namespace

bool repair_plan_for(const void* unlocked, const uint32_t* ids, const uint8_t* levels, int slots, repair::Plan* out, bool unseen_learned) {
    return repair_plan_for_key(unlocked ? owner_of(unlocked) : 0, ids, levels, slots, out, unseen_learned);
}

bool repair_plan_for_entity(uint32_t world, KilnEntity e, const uint32_t* ids, const uint8_t* levels, int slots, repair::Plan* out) {
    return repair_plan_for_key(e ? key_of(world, e) : 0, ids, levels, slots, out);
}

bool shadow_login_waits(const void* unlocked, const uint32_t* ids, const uint8_t* levels, int slots) {
    if (!unlocked || !ids || !levels || slots <= 0) return false;
    if (!g_any.load(std::memory_order_acquire) || !g_bridges_on.load(std::memory_order_acquire)) return false;
    const repair::Graph* ng = g_native_graph.get();
    const NodesSnap* ns = g_nodes.get();
    if (!ng || ng->nodes.empty() || !ns || ns->sg.native_to_shadow.empty()) return false;
    constexpr uint64_t kGaveUp = ~0ull;
    const uint64_t key = owner_of(unlocked);
    const LevelsSnap* ls = key ? g_levels.get() : nullptr;
    const Levels* lv = nullptr;
    if (ls) {
        auto it = ls->m.find(key);
        if (it != ls->m.end()) lv = &it->second;
    }
    // Also count shadow nodes still sitting in the save list: strip_raw is about to migrate them into the table.
    // Only count them once `unlocked` is mapped to a player key: if `key == 0`, migrate() would fail, so wait briefly
    // for pre_server() to map this component first.
    std::unordered_set<uint32_t> migrating;
    if (key) {
        for (int i = 0; i < slots; ++i)
            if (ids[i] && ns->m.count(ids[i])) migrating.insert(ids[i]);
    }
    auto cur_shadow = [&](uint32_t sid) {
        if (migrating.count(sid)) return true;
        if (!lv) return false;
        auto it = lv->find(sid);
        return it != lv->end() && it->second > 0;
    };
    const bool needs_wait = repair::could_shadow_bridge_any(*ng, &ns->sg, true, cur_shadow, ids, levels, slots);
    const auto a = reinterpret_cast<uintptr_t>(unlocked);
    const uint64_t now = GetTickCount64();
    std::lock_guard lock(g_wait_mu);
    auto it = g_shadow_waiting.find(a);
    if (!needs_wait) {
        if (it != g_shadow_waiting.end()) {
            const bool same_wait = it->second.key ? it->second.key == key
                                                  : !(now >= it->second.last_seen && now - it->second.last_seen > kUnmappedMs);
            if (it->second.since != kGaveUp && key && same_wait) {
                const uint64_t waited = now >= it->second.since ? now - it->second.since : 0;
                logf(KILN_LOG_INFO, "skills: the game's join check of entity %u waited %llu ms for carried shadow data",
                     static_cast<unsigned>(key & 0xffffffffu), static_cast<unsigned long long>(waited));
            }
            g_shadow_waiting.erase(it);
        }
        return false;
    }
    if (it != g_shadow_waiting.end()) {
        if (it->second.key && key != it->second.key) {
            // Another player entity (or a freshly spawned unmapped entity) reused this ECS component slot: start fresh.
            it->second = ShadowWait{now, key, now};
        } else if (!it->second.key && now >= it->second.last_seen && now - it->second.last_seen > kUnmappedMs) {
            // Stale unmapped entry (abandoned mid-wait or timed out) from an earlier entity at this slot: start fresh.
            it->second = ShadowWait{now, key, now};
        } else if (!it->second.key && key) {
            if (it->second.since == kGaveUp) it->second = ShadowWait{now, key, now};
            else it->second.key = key, it->second.last_seen = now;
        }
    }
    if (it != g_shadow_waiting.end() && it->second.since == kGaveUp) {
        it->second.last_seen = now;
        return false;
    }
    // Only hold real joined players (entities in kiln.players' records); a lab player-template entity is judged at once.
    if (key && !g_recorded.count(key)) {
        if (it != g_shadow_waiting.end()) g_shadow_waiting.erase(it);
        return false;
    }
    if (it == g_shadow_waiting.end()) {
        if (g_shadow_waiting.size() >= 64) g_shadow_waiting.clear();
        it = g_shadow_waiting.emplace(a, ShadowWait{now, key, now}).first;
    }
    it->second.last_seen = now;
    const uint64_t waited = now >= it->second.since ? now - it->second.since : 0;
    if (waited < (key ? kShadowWaitMs : kUnmappedMs)) return true;
    it->second.since = kGaveUp;
    logf(KILN_LOG_INFO, "skills: the game's join check of %s waited %llu ms for carried shadow data and now repairs the tree against what is loaded",
         key ? "a player" : "a player not mapped yet", static_cast<unsigned long long>(waited));
    return false;
}

bool is_shadow(uint32_t node) {
    if (!g_any.load(std::memory_order_relaxed)) return false;
    const NodesSnap* ns = g_nodes.get();
    return ns && ns->m.count(node);
}

namespace {
// player_scan.h's view of the server world: kiln.world, and kiln.players' records read now (this is the tick thread)
struct WorldOps {
    KilnResult find(KilnEntity* out, uint32_t cap, uint32_t* n) { return W->find(H_PLAYERSTATE, out, cap, n); }
    uint32_t entity_count() { return W->entity_count ? W->entity_count() : 0; }
    bool records(std::vector<KilnEntity>* out) {
        if (!P) return false;
        for (uint32_t slot = 0; slot < KILN_PLAYERS_MAX_SLOTS; ++slot) {
            KilnPlayerSlotRaw r{};
            r.size = sizeof r;
            const KilnResult rc = P->raw_slot(slot, &r);
            if (rc == KILN_ERR_INVALID_ARGUMENT && slot > 0) break;  // past the last slot
            if (rc != KILN_OK) return false;  // no records on this build, not the tick thread, an unreadable record
            if (r.entity) out->push_back(r.entity);  // any state: a stale id is dropped by its PlayerState check
        }
        return true;
    }
    bool has_player_state(KilnEntity e) {
        uint32_t sz = 0;
        return W->component(e, H_PLAYERSTATE, &sz) != nullptr;
    }
};
}  // namespace

void pre_server() {
    if (!g_shadow_active.server() || !g_level.load(std::memory_order_acquire) || !W) return;
    if (g_server_scan_stale.exchange(false, std::memory_order_acq_rel)) {
        {
            std::lock_guard scan(g_scan_mu);
            g_scan.reset();
        }
        std::lock_guard wait(g_wait_mu);
        g_recorded.clear();
        g_waiting.clear();
        g_shadow_waiting.clear();
    }
    WorldOps ops;
    const bool want_recorded = g_cost_wait.load(std::memory_order_acquire) || g_any.load(std::memory_order_acquire);
    std::vector<KilnEntity> players, recorded;
    {
        std::lock_guard scan(g_scan_mu);
        players = g_scan.step(ops);
        if (want_recorded) recorded = g_scan.recorded();
    }
    if (want_recorded) {
        std::lock_guard wait(g_wait_mu);
        g_recorded.clear();
        for (KilnEntity e : recorded) g_recorded.insert(key_of(KILN_WORLD_SERVER, e));
        if (!g_shadow_waiting.empty()) {
            const uint64_t now = GetTickCount64();
            std::erase_if(g_shadow_waiting, [&](const auto& kv) {
                if (kv.second.key != 0) return !g_recorded.count(kv.second.key);
                return now >= kv.second.last_seen && now - kv.second.last_seen > kUnmappedMs;
            });
        }
    }
    auto& addrs = g_server_addrs_scratch;
    addrs.clear();
    addrs.reserve(players.size() * 2);
    for (KilnEntity e : players) {
        uint32_t sz = 0;
        const uint64_t k = key_of(KILN_WORLD_SERVER, e);
        if (const void* p = W->component(e, H_UI, &sz)) addrs.emplace_back(reinterpret_cast<uintptr_t>(p), k);
        if (const void* p = W->component(e, H_UNLOCKED, &sz)) addrs.emplace_back(reinterpret_cast<uintptr_t>(p), k);
    }
    std::sort(addrs.begin(), addrs.end());
    std::lock_guard lock(g_mu);
    if (!g_shadow_active.server()) {
        // An active -> idle transition raced this scan: do not resurrect stale server addresses and re-arm scan reset.
        g_server_scan_stale.store(true, std::memory_order_release);
        return;
    }
    if (addrs == g_server_addrs) return;
    g_server_addrs = addrs;
    publish_owners_locked();
}

void server_world_stopping() {
    std::lock_guard scan(g_scan_mu);
    if (g_scan.steps())
        logf(KILN_LOG_INFO, "shadow: the players' skill components were found with %llu walk(s) of the entity map in %llu "
             "server step(s); the players' records (kiln.players) were read on %llu of them",
             static_cast<unsigned long long>(g_scan.walks()), static_cast<unsigned long long>(g_scan.steps()),
             static_cast<unsigned long long>(g_scan.record_steps()));
    g_scan.reset();
    // the next world's players are other entities: each join check waits for its own record again
    std::lock_guard wait(g_wait_mu);
    g_given.clear();
    g_recorded.clear();
    g_waiting.clear();
    g_shadow_waiting.clear();
}

bool login_waits(const void* unlocked) {
    // without the shadow hooks there is no record to wait for (cost_paid_set answers UNAVAILABLE)
    if (!g_cost_wait.load(std::memory_order_relaxed) || !g_level.load(std::memory_order_relaxed) || !unlocked) return false;
    constexpr uint64_t kGaveUp = ~0ull;
    const uint64_t key = owner_of(unlocked);
    const auto a = reinterpret_cast<uintptr_t>(unlocked);
    const uint64_t now = GetTickCount64();
    std::lock_guard lock(g_wait_mu);
    auto it = g_waiting.find(a);
    if (key && g_given.count(key)) {
        if (it != g_waiting.end()) {
            if (it->second != kGaveUp)
                logf(KILN_LOG_INFO, "skill cost: the game's join check of entity %u waited %llu ms for the player's paid record (Kiln.Rules)",
                     static_cast<unsigned>(key & 0xffffffffu), static_cast<unsigned long long>(now - it->second));
            g_waiting.erase(it);
        }
        return false;
    }
    if (it != g_waiting.end() && it->second == kGaveUp) return false;  // waited once already: the game's own way from now on
    // only a joined player gets a record: a player-template entity (a lab's or a mod's 1_Player, no player record) is
    // judged at once, as before; a list not mapped to anyone yet waits for the next Pre to say whose it is
    if (key && !g_recorded.count(key)) {
        if (it != g_waiting.end()) g_waiting.erase(it);
        return false;
    }
    if (it == g_waiting.end()) {
        if (g_waiting.size() >= 64) g_waiting.clear();  // lists that never came back (a player who left while waiting)
        it = g_waiting.emplace(a, now).first;
    }
    if (now - it->second < (key ? kWaitMs : kUnmappedMs)) return true;
    it->second = kGaveUp;  // a check that keeps saying "not ready" by itself (its knowledge) is not held again
    logf(KILN_LOG_WARN, "skill cost: the game's join check of %s waited %llu s for the player's paid record (Kiln.Rules) and now "
         "judges the tree without it: levels taken under a skill cost rule count at the game's price there",
         key ? "a player" : "a player not mapped yet", static_cast<unsigned long long>(kWaitMs / 1000));
    return false;
}

namespace {
bool get_component(uintptr_t world, uint32_t hash, uint32_t e, const void** out) {
    Slice s{};
    if (!gf::world::getComponent::call(g_owner, &s, reinterpret_cast<void*>(world), hash, e).ok()) return false;
    *out = s.ptr;
    return true;
}
}  // namespace

void pre_client() {
    if (!g_shadow_active.client() || !g_level.load(std::memory_order_acquire) || !C || !g_has_get_component) return;
    KilnClientState st{sizeof st};
    if (C->state(&st) != KILN_OK || !st.local_player) return;
    const uintptr_t w = g_api->world(KILN_WORLD_CLIENT);
    if (!w) return;
    // on a host the ids are shared with the server world: the same table entry
    const uint32_t kind = st.session == KILN_SESSION_HOST ? KILN_WORLD_SERVER : KILN_WORLD_CLIENT;
    const uint64_t k = key_of(kind, st.local_player);
    auto& addrs = g_client_addrs_scratch;
    addrs.clear();
    const void* p = nullptr;
    if (get_component(w, H_UI, st.local_player, &p) && p) addrs.emplace_back(reinterpret_cast<uintptr_t>(p), k);
    if (get_component(w, H_UNLOCKED, st.local_player, &p) && p) addrs.emplace_back(reinterpret_cast<uintptr_t>(p), k);
    if (const uintptr_t play = g_api->singleton(w, kstr("G38UiPlayData")); play && L_masks)
        addrs.emplace_back(play + static_cast<uintptr_t>(L_masks), k);
    std::sort(addrs.begin(), addrs.end());
    std::lock_guard lock(g_mu);
    if (!g_shadow_active.client()) return;
    g_client_key.store(k, std::memory_order_release);
    if (addrs == g_client_addrs) return;
    g_client_addrs = addrs;
    publish_owners_locked();
}

bool migrate(const void* unlocked, uint32_t node, uint8_t level_byte) {
    const NodesSnap* ns = g_nodes.get();
    auto it = ns ? ns->m.find(node) : decltype(ns->m.end()){};
    if (!ns || it == ns->m.end()) return false;
    if (it->second.root) return true;  // kiln#355: a mod's root found in a save is taken out and never kept (cost 0: nothing was paid)
    const uint64_t key = owner_of(unlocked);
    if (!key) return false;
    uint8_t lv = static_cast<uint8_t>(std::max(1, level_byte >> 5));
    if (it->second.max && lv > it->second.max) lv = it->second.max;
    if (!it->second.max) lv = 1;
    std::lock_guard lock(g_mu);
    return edit_locked(key, [&](Levels& m) {
        const uint8_t cur = m.count(node) ? m[node] : 0;
        if (cur >= lv) return false;
        m[node] = lv;
        record_locked(key, node, cur, lv, KILN_SKILLS_SHADOW_MIGRATE);
        return true;
    });
}

// ---- table ----
KilnResult t_nodes(uint32_t* out, uint32_t cap, uint32_t* n) {
    const NodesSnap* ns = g_nodes.get();
    const uint32_t c = ns ? static_cast<uint32_t>(ns->order.size()) : 0;
    if (n) *n = c;
    for (uint32_t i = 0; i < c && i < cap && out; ++i) out[i] = ns->order[i];
    return c > cap && out ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}

KilnResult t_get(uint32_t world, KilnEntity e, KilnSkillsShadowEntry* out, uint32_t cap, uint32_t* n) {
    const LevelsSnap* s = g_levels.get();
    uint32_t c = 0;
    if (s)
        if (auto it = s->m.find(key_of(world, e)); it != s->m.end()) {
            for (auto& [id, lv] : it->second) {
                if (out && c < cap) out[c] = KilnSkillsShadowEntry{id, lv, {}};
                ++c;
            }
        }
    if (n) *n = c;
    return out && c > cap ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}

KilnResult t_set(uint32_t world, KilnEntity e, const KilnSkillsShadowEntry* in, uint32_t n) {
    if (!e || (n && !in)) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_level) return KILN_ERR_UNAVAILABLE;
    const NodesSnap* ns = g_nodes.get();
    const uint64_t key = key_of(world, e);
    std::lock_guard lock(g_mu);
    edit_locked(key, [&](Levels& lv) {
        Levels next;
        for (uint32_t i = 0; i < n; ++i) {
            auto it = ns ? ns->m.find(in[i].node) : decltype(ns->m.end()){};
            if (!ns || it == ns->m.end() || !in[i].level || it->second.root) continue;  // kiln#355: a mod's root is never taken
            next[in[i].node] = static_cast<uint8_t>(it->second.max ? std::min<uint8_t>(in[i].level, it->second.max) : 1);
        }
        if (next == lv) return false;
        for (auto& [id, l] : lv)
            if (!next.count(id)) record_locked(key, id, l, 0, KILN_SKILLS_SHADOW_SET);
        for (auto& [id, l] : next)
            if (!lv.count(id) || lv[id] != l) record_locked(key, id, lv.count(id) ? lv[id] : 0, l, KILN_SKILLS_SHADOW_SET);
        lv = std::move(next);
        return true;
    });
    return KILN_OK;
}

KilnResult t_scope(uint32_t world, KilnEntity e) {
    t_scope_key = e ? key_of(world, e) : 0;
    t_kiln_unlock.on = false;  // a note never outlives the unlock it was made for
    return KILN_OK;
}

KilnResult t_level(uint32_t world, KilnEntity e, uint32_t node, uint32_t* level, uint32_t* max_level) {
    const NodesSnap* ns = g_nodes.get();
    if (!ns || !g_any.load(std::memory_order_relaxed)) return KILN_ERR_NOT_FOUND;
    auto it = ns->m.find(node);
    if (it == ns->m.end()) return KILN_ERR_NOT_FOUND;
    if (level) *level = level_of(key_of(world, e), node);
    if (max_level) *max_level = it->second.max;
    return KILN_OK;
}

KilnResult t_reset(uint32_t world, KilnEntity e, uint32_t* levels) {
    if (!e) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_level) return KILN_ERR_UNAVAILABLE;
    const uint64_t key = key_of(world, e);
    uint32_t n = 0;
    std::lock_guard lock(g_mu);
    edit_locked(key, [&](Levels& lv) {
        if (lv.empty()) return false;
        for (auto& [id, l] : lv) {
            n += l;
            record_locked(key, id, l, 0, KILN_SKILLS_SHADOW_RESET);
        }
        lv.clear();
        return true;
    });
    if (levels) *levels = n;
    return KILN_OK;
}

KilnResult t_linked(uint32_t world, KilnEntity e, const void* ui, void* tree, uint32_t without, int32_t* ok) {
    if (!ok || !ui || !tree) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_level) return KILN_ERR_UNAVAILABLE;
    const NodesSnap* ns = g_nodes.get();
    const LevelsSnap* ls = g_levels.get();
    *ok = 1;
    if (!ns || !ls) return KILN_OK;
    auto it = ls->m.find(key_of(world, e));
    if (it == ls->m.end()) return KILN_OK;
    const repair::Graph* ng = g_native_graph.get();
    uint64_t ui_masks[4] = {};
    if (g_bridges_on.load(std::memory_order_acquire) && ng && !ng->nodes.empty() && read_masks(ui, ui_masks)) {
        const Levels& lv = it->second;
        auto shadow_without = [&](uint32_t sid) {
            if (sid == without) return false;
            auto j = lv.find(sid);
            return j != lv.end() && j->second > 0;
        };
        *ok = repair::masks_connected(*ng, &ns->sg, true, ui_masks, shadow_without, /*check_shadow_nodes=*/true) ? 1 : 0;
        return KILN_OK;
    }
    const auto* masks = static_cast<const uint8_t*>(ui);
    *ok = all_linked(it->second, *ns, without, [&](uint32_t id) {
              const auto r = gf::skills::isUnlocked::call(g_owner, id, const_cast<uint8_t*>(masks), tree);
              return r.ok() && r.value;
          })
              ? 1
              : 0;
    return KILN_OK;
}

KilnResult t_changes(uint64_t after, KilnSkillsShadowChange* out, uint32_t cap, uint32_t* n) {
    std::lock_guard lock(g_mu);
    std::vector<KilnSkillsShadowChange> v;
    for (auto& c : g_ring)
        if (c.seq > after) v.push_back(c);
    std::sort(v.begin(), v.end(), [](auto& a, auto& b) { return a.seq < b.seq; });
    if (n) *n = static_cast<uint32_t>(v.size());
    for (uint32_t i = 0; i < v.size() && i < cap && out; ++i) out[i] = v[i];
    return out && v.size() > cap ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}

namespace {
void* server_tree() {
    const uintptr_t w = g_api->server_world();
    return w ? reinterpret_cast<void*>(g_api->singleton(w, kstr("g38_skilltree::SkillTree"))) : nullptr;
}
}  // namespace

KilnResult t_spent(KilnEntity e, int32_t* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!g_level || !W) return KILN_ERR_UNAVAILABLE;
    void* tree = server_tree();
    uint32_t sz = 0;
    const auto* ui = static_cast<const uint8_t*>(W->component(e, H_UI, &sz));
    if (!tree || !ui || sz != 136) return KILN_ERR_NOT_FOUND;
    pre_server();  // the address map of this very step
    t_pending.on = false;  // Kiln's own sum is no unlock's cost check
    t_kiln_query = true;
    const auto res = gf::skills::pointsSpent::call(g_owner, const_cast<uint8_t*>(ui), const_cast<uint8_t*>(ui + 0x20), tree);
    t_kiln_query = false;
    if (!res.ok()) return KILN_ERR_INTERNAL;
    *out = res.value;
    return KILN_OK;
}

// ---- skill unlock cost ----
void set_native_cost(bool (*fn)(uint32_t id, void* tree, NativeNode* out)) { g_native_node = fn; }

KilnResult t_cost_wait(int32_t on) {
    bool was_server = false;
    bool was_client = false;
    bool was_wait = false;
    {
        std::lock_guard lock(g_mu);
        was_server = g_shadow_active.server();
        was_client = g_shadow_active.client();
        was_wait = g_cost_wait.load(std::memory_order_relaxed);
        g_cost_wait.store(on != 0, std::memory_order_release);  // login_waits also needs the shadow hooks (g_level)
        sync_shadow_active_locked();
    }
    refresh_activated_worlds(was_server, was_client, !was_wait && on != 0);
    return KILN_OK;
}

KilnResult t_cost_forget(uint32_t world, KilnEntity e) {
    if (!e) return KILN_ERR_INVALID_ARGUMENT;
    const uint64_t key = key_of(world, e);
    {
        std::lock_guard lock(g_mu);
        cost_edit_locked(key, [](CostEntry& c) {
            if (c.ledger.empty() && !(c.factor < 1.0f)) return false;
            c.ledger.clear();
            c.factor = 1.0f;
            return true;
        });
    }
    sync_shadow_hooks();
    std::lock_guard wait(g_wait_mu);
    g_given.erase(key);
    return KILN_OK;
}

KilnResult t_cost_set(uint32_t world, KilnEntity e, float factor) {
    if (!e || !std::isfinite(factor) || factor < 0.0f || factor > 1.0f) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_level) return KILN_ERR_UNAVAILABLE;
    bool was_server = false;
    bool was_client = false;
    bool was_wait = false;
    {
        std::lock_guard lock(g_mu);
        was_server = g_shadow_active.server();
        was_client = g_shadow_active.client();
        was_wait = g_cost_wait.load(std::memory_order_relaxed);
        if (factor < 1.0f) g_cost_wait.store(true, std::memory_order_release);  // records will exist: every later join check waits for its player's
        cost_edit_locked(key_of(world, e), [&](CostEntry& c) {
            if (c.factor == factor) return false;
            c.factor = factor;
            return true;
        });
        sync_shadow_active_locked();
    }
    sync_shadow_hooks();
    if (!g_level.load(std::memory_order_acquire)) return KILN_ERR_UNAVAILABLE;  // the hooks did not arm (why_off)
    refresh_activated_worlds(was_server, was_client, !was_wait && factor < 1.0f);
    return KILN_OK;
}

KilnResult t_cost_paid(uint32_t world, KilnEntity e, KilnSkillsPaid* out, uint32_t cap, uint32_t* n) {
    const CostEntry* c = cost_of(key_of(world, e));
    const auto rows = c ? c->ledger.rows() : std::vector<std::pair<uint32_t, uint16_t>>{};
    if (n) *n = static_cast<uint32_t>(rows.size());
    for (uint32_t i = 0; i < rows.size() && i < cap && out; ++i) out[i] = KilnSkillsPaid{rows[i].first, rows[i].second, 0};
    return out && rows.size() > cap ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}

KilnResult t_cost_paid_set(uint32_t world, KilnEntity e, const KilnSkillsPaid* in, uint32_t n) {
    if (!e || (n && !in) || n > 4096) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_level) return KILN_ERR_UNAVAILABLE;
    std::vector<std::pair<uint32_t, uint16_t>> rows;
    rows.reserve(n);
    for (uint32_t i = 0; i < n; ++i) rows.emplace_back(in[i].node, in[i].discount);
    bool was_server = false;
    bool was_client = false;
    bool was_wait = false;
    {
        std::lock_guard lock(g_mu);
        was_server = g_shadow_active.server();
        was_client = g_shadow_active.client();
        was_wait = g_cost_wait.load(std::memory_order_relaxed);
        if (n) g_cost_wait.store(true, std::memory_order_release);
        cost_edit_locked(key_of(world, e), [&](CostEntry& c) {
            c.ledger.assign(rows.data(), rows.size());
            return true;
        });
        sync_shadow_active_locked();
    }
    sync_shadow_hooks();
    if (!g_level.load(std::memory_order_acquire)) return KILN_ERR_UNAVAILABLE;  // the hooks did not arm (why_off)
    // the player's record is in: their join check may judge the tree (login_waits)
    {
        std::lock_guard wait(g_wait_mu);
        g_given.insert(key_of(world, e));
    }
    refresh_activated_worlds(was_server, was_client, !was_wait && n > 0);
    return KILN_OK;
}

KilnResult t_cost_discount(uint32_t world, KilnEntity e, int32_t* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    const uint64_t key = key_of(world, e);
    const CostEntry* c = cost_of(key);
    int64_t t = c ? c->ledger.total() : 0;
    // on the server's tick: only what the player has taken now counts, as the server's own PointsSpent counts it (rows of
    // levels they no longer have would make their screen promise points the server won't give)
    if (c && world == KILN_WORLD_SERVER && W && g_api->on_tick_thread()) {
        uint32_t sz = 0;
        void* tree = server_tree();
        const auto* ui = static_cast<const uint8_t*>(W->component(e, H_UI, &sz));
        if (tree && ui && sz == 136) t = counted_for(key, c, ui, ui + 0x20, tree);
    }
    *out = t > INT32_MAX ? INT32_MAX : static_cast<int32_t>(t);
    return KILN_OK;
}

KilnResult t_cost_client(float factor, int32_t discount) {
    if (!std::isfinite(factor) || factor < 0.0f || factor > 1.0f || discount < 0) return KILN_ERR_INVALID_ARGUMENT;
    bool was_server = false;
    bool was_client = false;
    {
        std::lock_guard lock(g_mu);
        was_server = g_shadow_active.server();
        was_client = g_shadow_active.client();
        g_client_factor.store(factor);
        g_client_fixed.store(discount);
        // the server's count includes what this game predicted: its own record of the local player starts again (a client
        // world's key only: a hosting game's own player is the server world's, whose record is the server's)
        const uint64_t ck = g_client_key.load();
        if (client_side(ck)) cost_edit_locked(ck, [](CostEntry& c) {
            if (c.ledger.empty()) return false;
            c.ledger.clear();
            return true;
        });
        const CostSnap* s = g_cost.get();
        g_cost_any.store((s && !s->m.empty()) || factor < 1.0f || discount != 0, std::memory_order_release);
        sync_shadow_active_locked();
    }
    sync_shadow_hooks();
    refresh_activated_worlds(was_server, was_client);
    return KILN_OK;
}

uint64_t t_cost_seq() { return g_cost_seq.load(); }

// unlock-pricing: Kiln's own unlock charges what the game's own unlock charges under the player's rules. The price and
// the note come from unlock_note, the rule hk_reach applies to the game's unlock; hk_set records a noted level the same way.
KilnResult t_cost_unlock(uint32_t world, KilnEntity e, uint32_t node, void* tree, int32_t note, uint32_t* paid) {
    drop_stale_notes();        // this thread's notes are as of now: the note made below is not taken for a stale one
    t_kiln_unlock.on = false;  // every request replaces the earlier note, including a refused request
    if (!paid || !e || !tree) return KILN_ERR_INVALID_ARGUMENT;
    const uint64_t key = key_of(world, e);
    if (note && t_scope_key != key) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_level) return KILN_ERR_UNAVAILABLE;
    const uint16_t price = price_of(node, tree);
    PendingUnlock p;
    const bool noted = unlock_note(key, node, tree, &p);
    *paid = static_cast<uint32_t>(price - (noted ? std::min(p.discount, price) : uint16_t{0}));
    if (note && noted) t_kiln_unlock = p;
    return KILN_OK;
}

KilnResult t_is_unlocked(KilnEntity e, uint32_t node, int32_t* unlocked, int32_t* reachable) {
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!g_level || !W) return KILN_ERR_UNAVAILABLE;
    void* tree = server_tree();
    uint32_t sz = 0;
    const auto* ui = static_cast<const uint8_t*>(W->component(e, H_UI, &sz));
    if (!tree || !ui || sz != 136) return KILN_ERR_NOT_FOUND;
    pre_server();
    t_kiln_query = true;  // Kiln's own Reachable: no pending unlock
    const auto ru = gf::skills::isUnlocked::call(g_owner, node, const_cast<uint8_t*>(ui), tree);
    const auto rr = ru.ok() ? gf::skills::reachable::call(g_owner, node, const_cast<uint8_t*>(ui), tree)
                            : gf::CallResult<bool>{};
    t_kiln_query = false;
    if (!ru.ok() || !rr.ok()) return KILN_ERR_INTERNAL;
    if (unlocked) *unlocked = ru.value ? 1 : 0;
    if (reachable) *reachable = rr.value ? 1 : 0;
    return KILN_OK;
}

}  // namespace kiln::skills::shadow
#endif  // KILN_SKILLS_SHADOW_ACTIVE_ONLY
