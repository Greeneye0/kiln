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
#include "shadow.h"

#include <windows.h>

#include <algorithm>
#include <atomic>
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
};
struct NodesSnap {
    std::unordered_map<uint32_t, NodeInfo> m;
    std::vector<uint32_t> order;
    // kiln#323: native node id -> adjacent shadow node ids (non-root native nodes only, when native_graph is known)
    std::unordered_map<uint32_t, std::vector<uint32_t>> native_bridge;
    std::shared_ptr<const repair::Graph> native_graph;
    repair::ShadowGraph shadow_graph;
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
Pub<OwnersSnap> g_owners;
Pub<LevelsSnap> g_levels;
std::atomic<bool> g_any{false};  // the tree has shadow nodes
// kiln#323: bidirectional shadow <-> game skill bridges.
std::atomic<bool> g_conn_ready{false};    // init() found skills/TreeConnected resolved
std::atomic<bool> g_conn_faulted{false};  // TreeConnected hook faulted or failed to subscribe (bridges off until restart)
std::atomic<bool> g_bridges_on{false};    // local server/host TreeConnected hook active and unfaulted
// Remote client override pushed by Kiln.Skills (GameShadow.cs): -1 = local/host (use g_bridges_on), 0 = off, 1 = on.
std::atomic<int32_t> g_remote_bridges{-1};
void sync_shadow_hooks();
std::vector<std::pair<uintptr_t, uint64_t>> g_server_addrs, g_client_addrs;
std::atomic<bool> g_has_server_addrs{false};
std::atomic<bool> g_has_client_addrs{false};
std::atomic<bool> g_server_scan_stale{false};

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
// Perf Lane 1: fast-path gate so pre_server() and pre_client() do zero ECS work when neither shadow nodes nor cost rules are active.
struct ShadowActive {
    bool server() const {
        return g_any.load(std::memory_order_acquire) || g_cost_any.load(std::memory_order_acquire) ||
               g_cost_wait.load(std::memory_order_acquire);
    }
    bool client() const {
        return g_any.load(std::memory_order_acquire) || g_cost_any.load(std::memory_order_acquire);
    }
};
constexpr ShadowActive g_shadow_active{};
std::mutex g_wait_mu;
std::unordered_set<uint64_t> g_given;
std::unordered_set<uint64_t> g_recorded;            // the players' records' entities (pre_server): joined players
std::atomic<bool> g_has_recorded{false};
std::unordered_map<uintptr_t, uint64_t> g_waiting;  // UnlockedSkillNodes address -> since (GetTickCount64)
// kiln#323: join-check wait for carried shadow table load / pre-33.4 shadow migration.
struct ShadowWait {
    uint64_t since = 0;      // GetTickCount64 when waiting started, or kGaveUp after timeout
    uint64_t key = 0;        // owner_of(unlocked) when last seen (0 = unmapped)
    uint64_t last_seen = 0;  // GetTickCount64 when last observed
};
std::unordered_set<uint64_t> g_shadow_given;
std::unordered_map<uintptr_t, ShadowWait> g_shadow_waiting;
constexpr uint64_t kWaitMs = 10000;                 // a joined player's record (Kiln.Rules gives it a step or two after)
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
    if (g_ring.size() < 256) g_ring.push_back(c);
    else g_ring[c.seq % 256] = c;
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
        for (const auto& [src, root] : n.from)
            if (root || (!ns.m.count(src) && native(src))) return true;
        for (uint32_t dst : n.to)
            if (!ns.m.count(dst) && native(dst)) return true;
        (void)id;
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

// SEH helpers (plain POD only, no C++ objects with destructors).
bool read_masks(const void* ui, uint8_t out[32]) {
    if (!ui) return false;
    __try {
        std::memcpy(out, ui, 32);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool copy_unlocked_raw(const uint8_t* unlocked, uint32_t slots, uint32_t ids_off, uint32_t levels_off,
                       uint32_t* ids, uint8_t* levels) {
    if (!unlocked || !slots) return false;
    __try {
        std::memcpy(ids, unlocked + ids_off, size_t{slots} * sizeof(uint32_t));
        std::memcpy(levels, unlocked + levels_off, slots);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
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
            const auto* ui = static_cast<const uint8_t*>(ev.uiMasks);
            const uint64_t key = owner_of(ui);
            const uint8_t lv = level_of(key, ev.nodeId);
            bool ok = false;
            if (lv > 0) {
                ok = it->second.max > 0 && lv < it->second.max;  // the game: more levels only
            } else {
                for (auto& [src, root] : it->second.from)
                    if (root || unlocked_any(src, ui, ev.tree, ns, key)) {
                        ok = true;
                        break;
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
    // kiln#323: bidirectional shadow -> game bridge. When the game's native Reachable returned false for a locked
    // native node, open it if an adjacent shadow node is learned for this player (only while TreeConnected is active).
    if (!ev.unwinding() && !ev.cancelled() && !ev.result() &&
        g_bridges_on.load(std::memory_order_acquire) && g_any.load(std::memory_order_acquire)) {
        const NodesSnap* ns = g_nodes.get();
        const uint64_t key = ns ? owner_of(ev.uiMasks) : 0;
        if (key) {
            if (auto bit = ns->native_bridge.find(ev.nodeId); bit != ns->native_bridge.end()) {
                // Only a locked native node can be opened by a shadow neighbour: an already-unlocked node's false means
                // maxLevel reached (or maxLevel == 0) and must stay false.
                const auto u = gf::skills::isUnlocked::call(g_owner, ev.nodeId, ev.uiMasks, ev.tree);
                if (u.ok() && !u.value) {
                    for (uint32_t sid : bit->second) {
                        if (level_of(key, sid) > 0) {
                            ev.set_result(true);
                            break;
                        }
                    }
                }
            }
        }
    }
    if (!g_cost_any.load(std::memory_order_relaxed)) return;
    t_pending.on = false;
    // only the game's own unlock handler (Reachable's one call site): never Kiln's queries (t_is_unlocked) or its scoped
    // calls (kiln.progression: its plan on scratch copies, its own unlock, which notes through cost_unlock instead)
    if (ev.unwinding() || !ev.result() || t_scope_key || t_kiln_query) return;
    PendingUnlock p;
    if (unlock_note(owner_of(ev.uiMasks), ev.nodeId, ev.tree, &p)) t_pending = p;
}

// kiln#323: combined native + shadow connectivity for skills/TreeConnected(ui, tree) (unlearn & join check).
void on_tree_connected_before(gf::skills::treeConnected::BeforeEvent& ev) {
    drop_stale_notes();
    if (!g_bridges_on.load(std::memory_order_acquire) || !g_any.load(std::memory_order_acquire)) return;
    const NodesSnap* ns = g_nodes.get();
    if (!ns || !ns->native_graph || ns->native_graph->nodes.empty() || ns->shadow_graph.nodes.empty()) return;
    const uint64_t key = owner_of(ev.ui);
    if (!key) return;
    const LevelsSnap* ls = g_levels.get();
    auto lit = ls ? ls->m.find(key) : decltype(ls->m.end()){};
    if (!ls || lit == ls->m.end() || lit->second.empty()) return;  // no shadow levels: native check suffices
    uint8_t masks[32];
    if (!read_masks(ev.ui, masks)) return;
    const bool ok = repair::connected_masks(
        *ns->native_graph, ns->shadow_graph, masks,
        [&](uint32_t sid) {
            auto j = lit->second.find(sid);
            return j != lit->second.end() && j->second > 0;
        });
    ev.cancel(ok);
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
            if (!key) {
                ev.cancel(false);  // a scratch list: a shadow node cannot go into UnlockedSkillNodes
                return;
            }
            const uint8_t max = it->second.max;
            bool have_list = false;
            uint32_t list_slots = 0;
            uint32_t list_ids[256] = {};
            uint8_t list_levels[256] = {};
            if (!ev.unlock && g_bridges_on.load(std::memory_order_acquire) && ns->native_graph &&
                !ns->native_graph->nodes.empty() && !ns->shadow_graph.nodes.empty() && g_reset_layout.slots) {
                list_slots = std::min<uint32_t>(g_reset_layout.slots, 256);
                have_list = copy_unlocked_raw(static_cast<const uint8_t*>(ev.unlocked), list_slots,
                                              g_reset_layout.ids, g_reset_layout.levels, list_ids, list_levels);
            }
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
                    // the game's rule for its own nodes: an unlearn may not cut others off. With bidirectional bridges
                    // active (kiln#323), check combined native+shadow connectivity so unlearning the sole shadow bridge
                    // anchoring a learned game node is refused (and allowed once an alternate vanilla path exists).
                    if (nl == 0) {
                        if (have_list) {
                            std::unordered_set<uint32_t> remaining;
                            for (const auto& [sid, slv] : lv)
                                if (slv && sid != ev.nodeId) remaining.insert(sid);
                            if (!repair::connected_all_list(*ns->native_graph, ns->shadow_graph, list_ids, list_levels,
                                                            static_cast<int>(list_slots), remaining))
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
    gf::Subscription conn_before;  // kiln#323: skills/TreeConnected (optional; shadow nodes still work without it)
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
    g_bridges_on.store(false, std::memory_order_seq_cst);
    g_why.store("a shadow hook faulted and Kiln switched it off: nodes past the game's caps are refused",
                std::memory_order_release);
    g_level.store(0, std::memory_order_release);
    logf(KILN_LOG_WARN, "skills: a shadow hook faulted and was switched off; the shadow table is off until restart");
}

void on_conn_disabled(KilnHandle) {
    if (g_conn_faulted.exchange(true, std::memory_order_seq_cst)) return;
    g_bridges_on.store(false, std::memory_order_seq_cst);
    logf(KILN_LOG_WARN, "skills: the TreeConnected hook faulted and was switched off; shadow-to-game skill bridges are off until restart");
}

void disarm_shadow_subs_locked(ShadowSubs& s) {
    g_bridges_on.store(false, std::memory_order_seq_cst);
    if (s.is_before) g_disarms.fetch_add(1, std::memory_order_acq_rel);  // the threads' notes are stale from here
    // Unsubscribe before before after on every paired hook.
    s.ui_after.reset();
    s.conn_before.reset();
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
    const bool want_ui = lvl >= 2 && want_any;
    const bool want_conn = want_core && want_any && g_conn_ready.load(std::memory_order_acquire) &&
                           !g_conn_faulted.load(std::memory_order_acquire);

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
            g_bridges_on.store(false, std::memory_order_seq_cst);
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

    // kiln#323: TreeConnected hook is optional — if unavailable/faulted, shadow nodes still work one-way (bridges off).
    if (want_conn && !s.conn_before) {
        gf::Subscription s_conn =
            gf::skills::treeConnected::before(g_owner, &on_tree_connected_before, 0, 0, "skills/TreeConnected", &on_conn_disabled);
        if (check_sub(s_conn, "TreeConnected")) {
            s.conn_before = std::move(s_conn);
        } else {
            g_conn_faulted.store(true, std::memory_order_seq_cst);
            g_bridges_on.store(false, std::memory_order_seq_cst);
        }
    } else if (!want_conn && s.conn_before) {
        g_bridges_on.store(false, std::memory_order_seq_cst);
        s.conn_before.reset();
    }

    // Dekker store-then-recheck under seq_cst: prevents racing on_sub_disabled / on_conn_disabled from being overwritten.
    if (s.conn_before) {
        g_bridges_on.store(true, std::memory_order_seq_cst);
        if (g_faulted.load(std::memory_order_seq_cst) || g_conn_faulted.load(std::memory_order_seq_cst))
            g_bridges_on.store(false, std::memory_order_seq_cst);
    } else {
        g_bridges_on.store(false, std::memory_order_seq_cst);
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
    g_lazy_hooks_ready.store(false, std::memory_order_release);
    g_faulted.store(false, std::memory_order_seq_cst);
    g_conn_faulted.store(false, std::memory_order_seq_cst);
    g_bridges_on.store(false, std::memory_order_seq_cst);
    g_conn_ready.store(false, std::memory_order_release);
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
    g_conn_ready.store(gf::skills::treeConnected::is_resolved(), std::memory_order_release);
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

void set_tree(const std::vector<ShadowNode>& nodes, std::shared_ptr<const repair::Graph> native) {
    auto ns = std::make_unique<NodesSnap>();
    for (const ShadowNode& s : nodes) {
        NodeInfo& n = ns->m[s.id];
        n.cost = s.cost;
        n.max = s.max_level;
        n.from = s.from;
        n.to = s.to;
        ns->order.push_back(s.id);
    }
    ns->native_graph = std::move(native);
    auto add_bridge = [&](uint32_t native_id, uint32_t shadow_id) {
        auto& vec = ns->native_bridge[native_id];
        if (std::find(vec.begin(), vec.end(), shadow_id) == vec.end()) vec.push_back(shadow_id);
    };
    if (ns->native_graph) {
        ns->shadow_graph = repair::make_shadow_graph(*ns->native_graph, nodes);
        for (const auto& [nid, sids] : ns->shadow_graph.from_native) {
            auto nit = ns->native_graph->at.find(nid);
            if (nit == ns->native_graph->at.end() || ns->native_graph->nodes[nit->second].type == kRoot) continue;
            for (uint32_t sid : sids) add_bridge(nid, sid);
        }
    } else {
        for (const ShadowNode& s : nodes) {
            for (const auto& [src, is_root] : s.from)
                if (!is_root && !ns->m.count(src)) add_bridge(src, s.id);
            for (uint32_t dst : s.to)
                if (!ns->m.count(dst)) add_bridge(dst, s.id);
        }
    }
    {
        std::lock_guard lock(g_mu);
        g_any.store(!ns->m.empty(), std::memory_order_release);
        g_nodes.publish(std::move(ns));
    }
    std::lock_guard lock(g_subs_mu);
    g_tree_hold = false;  // the nodes are published: g_any holds the hooks from here
    sync_shadow_hooks_locked();
}

bool is_shadow(uint32_t node) {
    if (!g_any.load(std::memory_order_relaxed)) return false;
    const NodesSnap* ns = g_nodes.get();
    return ns && ns->m.count(node);
}

bool bridges_enabled() { return g_bridges_on.load(std::memory_order_acquire); }

namespace {
bool server_bridges_advertised() {
    if (g_level.load(std::memory_order_acquire) < 1 || g_faulted.load(std::memory_order_acquire) ||
        g_conn_faulted.load(std::memory_order_acquire))
        return false;
    return g_any.load(std::memory_order_acquire) ? g_bridges_on.load(std::memory_order_acquire)
                                                 : g_conn_ready.load(std::memory_order_acquire);
}
}  // namespace

bool shadow_to_native_blocked() {
    const int32_t remote = g_remote_bridges.load(std::memory_order_acquire);
    if (remote >= 0) return remote == 0;
    return !bridges_enabled();
}

KilnResult t_bridge_state(int32_t set, int32_t val, int32_t* out_active) {
    if (!set) {
        if (!out_active) return KILN_ERR_INVALID_ARGUMENT;
        *out_active = server_bridges_advertised() ? 1 : 0;
        return KILN_OK;
    }
    g_remote_bridges.store(val < 0 ? -1 : (val ? 1 : 0), std::memory_order_release);
    if (out_active) *out_active = shadow_to_native_blocked() ? 0 : 1;
    return KILN_OK;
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

namespace {
constexpr uint64_t kShadowGaveUp = ~0ull;

void prune_shadow_waiting_locked(uint64_t now, bool prune_unrecorded) {
    for (auto it = g_shadow_waiting.begin(); it != g_shadow_waiting.end();) {
        const ShadowWait& w = it->second;
        const bool unrecorded = prune_unrecorded && w.key != 0 && !g_recorded.count(w.key);
        const bool stale_unmapped =
            w.key == 0 && w.since == kShadowGaveUp && (now < w.last_seen || now - w.last_seen > kUnmappedMs);
        if (unrecorded || stale_unmapped) it = g_shadow_waiting.erase(it);
        else ++it;
    }
}
}  // namespace

void pre_server() {
    if (!g_level.load(std::memory_order_acquire) || !W) return;
    if (!g_shadow_active.server()) {
        g_server_scan_stale.store(true, std::memory_order_release);
        if (g_has_server_addrs.load(std::memory_order_acquire)) {
            std::lock_guard lock(g_mu);
            if (!g_shadow_active.server() && !g_server_addrs.empty()) {
                g_server_addrs.clear();
                g_has_server_addrs.store(false, std::memory_order_release);
                publish_owners_locked();
            }
        }
        if (g_has_recorded.load(std::memory_order_acquire)) {
            std::lock_guard wait(g_wait_mu);
            if (!g_shadow_active.server()) {
                g_recorded.clear();
                g_shadow_given.clear();
                g_shadow_waiting.clear();
                g_has_recorded.store(false, std::memory_order_release);
            }
        }
        return;
    }
    const bool need_scan_invalidate = g_server_scan_stale.exchange(false, std::memory_order_acq_rel);
    // Single load of g_cost_wait (plus g_any for shadow_login_waits) so recorded snapshot and g_recorded stay in sync.
    const bool want_recorded = g_cost_wait.load(std::memory_order_acquire) || g_any.load(std::memory_order_acquire);
    WorldOps ops;
    std::vector<KilnEntity> players, recorded;
    bool had_records = false;
    {
        std::lock_guard scan(g_scan_mu);
        if (need_scan_invalidate) g_scan.invalidate();
        players = g_scan.step(ops);
        if (want_recorded) {
            had_records = g_scan.had_records();
            recorded = g_scan.recorded();
        }
    }
    if (want_recorded) {
        const uint64_t now = GetTickCount64();
        std::lock_guard wait(g_wait_mu);
        g_recorded.clear();
        for (KilnEntity e : recorded) g_recorded.insert(key_of(KILN_WORLD_SERVER, e));
        if (had_records) {
            for (auto it = g_shadow_given.begin(); it != g_shadow_given.end();) {
                if (!g_recorded.count(*it)) it = g_shadow_given.erase(it);
                else ++it;
            }
        }
        prune_shadow_waiting_locked(now, had_records);
        g_has_recorded.store(!g_recorded.empty() || !g_shadow_given.empty() || !g_shadow_waiting.empty(),
                             std::memory_order_release);
    }
    std::vector<std::pair<uintptr_t, uint64_t>> addrs;
    for (KilnEntity e : players) {
        uint32_t sz = 0;
        const uint64_t k = key_of(KILN_WORLD_SERVER, e);
        if (const void* p = W->component(e, H_UI, &sz)) addrs.emplace_back(reinterpret_cast<uintptr_t>(p), k);
        if (const void* p = W->component(e, H_UNLOCKED, &sz)) addrs.emplace_back(reinterpret_cast<uintptr_t>(p), k);
    }
    std::sort(addrs.begin(), addrs.end());
    std::lock_guard lock(g_mu);
    if (!g_shadow_active.server()) {
        // Went idle while scanning: restore stale flag so the next active step walks fresh.
        g_server_scan_stale.store(true, std::memory_order_release);
        if (!g_server_addrs.empty()) {
            g_server_addrs.clear();
            g_has_server_addrs.store(false, std::memory_order_release);
            publish_owners_locked();
        }
        return;
    }
    if (addrs == g_server_addrs) return;
    g_server_addrs = std::move(addrs);
    g_has_server_addrs.store(!g_server_addrs.empty(), std::memory_order_release);
    publish_owners_locked();
}

void server_world_stopping() {
    {
        std::lock_guard scan(g_scan_mu);
        if (g_scan.steps())
            logf(KILN_LOG_INFO, "shadow: the players' skill components were found with %llu walk(s) of the entity map in %llu "
                 "server step(s); the players' records (kiln.players) were read on %llu of them",
                 static_cast<unsigned long long>(g_scan.walks()), static_cast<unsigned long long>(g_scan.steps()),
                 static_cast<unsigned long long>(g_scan.record_steps()));
        g_scan.reset();
    }
    g_server_scan_stale.store(false, std::memory_order_release);
    // the next world's players are other entities: each join check waits for its own record again
    {
        std::lock_guard wait(g_wait_mu);
        g_given.clear();
        g_recorded.clear();
        g_waiting.clear();
        g_shadow_given.clear();
        g_shadow_waiting.clear();
        g_has_recorded.store(false, std::memory_order_release);
    }
    std::lock_guard lock(g_mu);
    if (!g_server_addrs.empty()) {
        g_server_addrs.clear();
        g_has_server_addrs.store(false, std::memory_order_release);
        publish_owners_locked();
    }
}

bool shadow_login_waits(const void* unlocked) {
    if (!g_any.load(std::memory_order_acquire) || !g_level.load(std::memory_order_acquire) || !unlocked) return false;
    const NodesSnap* ns = g_nodes.get();
    if (!ns || ns->m.empty()) return false;
    const bool bridges = g_bridges_on.load(std::memory_order_acquire);
    const uint32_t slots = g_reset_layout.slots ? std::min<uint32_t>(g_reset_layout.slots, 256) : 256u;
    const uint32_t ids_off = g_reset_layout.slots ? g_reset_layout.ids : 4u;
    const uint32_t levels_off = g_reset_layout.slots ? g_reset_layout.levels : 0x804u;
    uint32_t ids[256] = {};
    uint8_t levels[256] = {};
    bool has_any = true, has_shadow = false;
    if (copy_unlocked_raw(static_cast<const uint8_t*>(unlocked), slots, ids_off, levels_off, ids, levels)) {
        has_any = false;
        for (uint32_t i = 0; i < slots; ++i) {
            if (!ids[i]) continue;
            has_any = true;
            if (ns->m.count(ids[i])) has_shadow = true;
        }
    }
    // Without bridges, only an unmapped list holding pre-33.4 shadow nodes needs to wait for pre_server() mapping.
    // An empty list (new player or lab 1_Player template) has neither bridged native nodes nor shadow nodes to migrate.
    if (!bridges && !has_shadow) return false;
    if (!has_any && !has_shadow) return false;

    const uint64_t key = owner_of(unlocked);
    const auto a = reinterpret_cast<uintptr_t>(unlocked);
    const uint64_t now = GetTickCount64();
    std::lock_guard lock(g_wait_mu);
    auto it = g_shadow_waiting.find(a);
    if (key) {
        // When bridges are off we only waited for pre_server() to map the entity so migrate() succeeds.
        if (!bridges) {
            if (it != g_shadow_waiting.end()) g_shadow_waiting.erase(it);
            return false;
        }
        if (g_shadow_given.count(key)) {
            if (it != g_shadow_waiting.end()) {
                if (it->second.since != kShadowGaveUp && now >= it->second.since)
                    logf(KILN_LOG_INFO, "shadow: the game's join check of entity %u waited %llu ms for the player's shadow table (Kiln.Skills)",
                         static_cast<unsigned>(key & 0xffffffffu), static_cast<unsigned long long>(now - it->second.since));
                g_shadow_waiting.erase(it);
            }
            return false;
        }
        // Only joined players in kiln.players' records receive carried shadow tables; template entities proceed at once.
        if (!g_recorded.count(key)) {
            if (it != g_shadow_waiting.end()) g_shadow_waiting.erase(it);
            return false;
        }
        if (it != g_shadow_waiting.end()) {
            if (it->second.key != key) {
                // Entity reuse of this ECS slot, or transition from unmapped (0) to mapped (key): start fresh for `key`.
                it->second = ShadowWait{now, key, now};
            } else {
                it->second.last_seen = now;
                if (it->second.since == kShadowGaveUp) return false;
            }
        } else {
            if (g_shadow_waiting.size() >= 64) g_shadow_waiting.clear();
            it = g_shadow_waiting.emplace(a, ShadowWait{now, key, now}).first;
        }
        g_has_recorded.store(true, std::memory_order_release);
        if (now < it->second.since) it->second.since = now;
        if (now - it->second.since < kWaitMs) return true;
        it->second.since = kShadowGaveUp;
        logf(KILN_LOG_WARN, "shadow: the game's join check of entity %u waited %llu s for the player's shadow table (Kiln.Skills) and now "
             "judges the tree without it", static_cast<unsigned>(key & 0xffffffffu), static_cast<unsigned long long>(kWaitMs / 1000));
        return false;
    }

    // Unmapped component address (key == 0): wait up to kUnmappedMs for pre_server() to map this entity.
    // Reset mapped->unmapped transitions and idle (> kUnmappedMs) unmapped kGaveUp entries so ECS slot reuse never
    // inherits a stale timeout and drops pre-33.4 migration or bridged native nodes.
    if (it != g_shadow_waiting.end()) {
        const bool was_mapped = it->second.key != 0;
        const bool stale_timeout =
            it->second.since == kShadowGaveUp && (now < it->second.last_seen || now - it->second.last_seen > kUnmappedMs);
        if (was_mapped || stale_timeout) {
            it->second = ShadowWait{now, 0, now};
        } else {
            it->second.last_seen = now;
            if (it->second.since == kShadowGaveUp) return false;
        }
    } else {
        if (g_shadow_waiting.size() >= 64) g_shadow_waiting.clear();
        it = g_shadow_waiting.emplace(a, ShadowWait{now, 0, now}).first;
    }
    g_has_recorded.store(true, std::memory_order_release);
    if (now < it->second.since) it->second.since = now;
    if (now - it->second.since < kUnmappedMs) return true;
    it->second.since = kShadowGaveUp;
    logf(KILN_LOG_WARN, "shadow: the game's join check of an unmapped player waited %llu ms for entity mapping and now judges the tree without it",
         static_cast<unsigned long long>(kUnmappedMs));
    return false;
}

namespace {
repair::Plan repair_plan_by_key(const repair::Graph& graph, uint64_t key, const uint32_t* ids,
                                const uint8_t* level_bytes, int slots) {
    if (!key || !g_bridges_on.load(std::memory_order_acquire) || !g_any.load(std::memory_order_acquire))
        return repair::plan(graph, ids, level_bytes, slots);
    const NodesSnap* ns = g_nodes.get();
    const LevelsSnap* ls = g_levels.get();
    if (!ns || !ls || ns->shadow_graph.nodes.empty()) return repair::plan(graph, ids, level_bytes, slots);
    auto lit = ls->m.find(key);
    if (lit == ls->m.end() || lit->second.empty()) return repair::plan(graph, ids, level_bytes, slots);
    std::unordered_set<uint32_t> unlocked_shadow;
    for (const auto& [sid, lv] : lit->second)
        if (lv > 0) unlocked_shadow.insert(sid);
    if (unlocked_shadow.empty()) return repair::plan(graph, ids, level_bytes, slots);
    return repair::plan(graph, ids, level_bytes, slots, &ns->shadow_graph, &unlocked_shadow);
}
}  // namespace

repair::Plan repair_plan(const repair::Graph& graph, const void* unlocked, const uint32_t* ids,
                         const uint8_t* level_bytes, int slots) {
    return repair_plan_by_key(graph, owner_of(unlocked), ids, level_bytes, slots);
}

repair::Plan repair_plan_for_entity(const repair::Graph& graph, uint32_t world, KilnEntity e,
                                    const uint32_t* ids, const uint8_t* level_bytes, int slots) {
    return repair_plan_by_key(graph, e ? key_of(world, e) : 0, ids, level_bytes, slots);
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
    if (!g_level.load(std::memory_order_acquire) || !C || !g_has_get_component) return;
    if (!g_shadow_active.client()) {
        if (g_has_client_addrs.load(std::memory_order_acquire) ||
            g_client_key.load(std::memory_order_acquire) != 0) {
            std::lock_guard lock(g_mu);
            if (!g_shadow_active.client()) {
                g_client_key.store(0, std::memory_order_release);
                if (!g_client_addrs.empty()) {
                    g_client_addrs.clear();
                    g_has_client_addrs.store(false, std::memory_order_release);
                    publish_owners_locked();
                }
            }
        }
        return;
    }
    KilnClientState st{sizeof st};
    if (C->state(&st) != KILN_OK || !st.local_player) return;
    const uintptr_t w = g_api->world(KILN_WORLD_CLIENT);
    if (!w) return;
    // on a host the ids are shared with the server world: the same table entry
    const uint32_t kind = st.session == KILN_SESSION_HOST ? KILN_WORLD_SERVER : KILN_WORLD_CLIENT;
    const uint64_t k = key_of(kind, st.local_player);
    std::vector<std::pair<uintptr_t, uint64_t>> addrs;
    const void* p = nullptr;
    if (get_component(w, H_UI, st.local_player, &p) && p) addrs.emplace_back(reinterpret_cast<uintptr_t>(p), k);
    if (get_component(w, H_UNLOCKED, st.local_player, &p) && p) addrs.emplace_back(reinterpret_cast<uintptr_t>(p), k);
    if (const uintptr_t play = g_api->singleton(w, kstr("G38UiPlayData")); play && L_masks)
        addrs.emplace_back(play + static_cast<uintptr_t>(L_masks), k);
    std::sort(addrs.begin(), addrs.end());
    std::lock_guard lock(g_mu);
    if (!g_shadow_active.client()) {
        g_client_key.store(0, std::memory_order_release);
        if (!g_client_addrs.empty()) {
            g_client_addrs.clear();
            g_has_client_addrs.store(false, std::memory_order_release);
            publish_owners_locked();
        }
        return;
    }
    g_client_key.store(k, std::memory_order_release);
    if (addrs == g_client_addrs) return;
    g_client_addrs = std::move(addrs);
    g_has_client_addrs.store(!g_client_addrs.empty(), std::memory_order_release);
    publish_owners_locked();
}

void client_world_stopping() {
    g_remote_bridges.store(-1, std::memory_order_release);
    std::lock_guard lock(g_mu);
    g_client_key.store(0, std::memory_order_release);
    if (!g_client_addrs.empty()) {
        g_client_addrs.clear();
        g_has_client_addrs.store(false, std::memory_order_release);
        publish_owners_locked();
    }
}

bool migrate(const void* unlocked, uint32_t node, uint8_t level_byte) {
    const uint64_t key = owner_of(unlocked);
    if (!key) return false;
    const NodesSnap* ns = g_nodes.get();
    auto it = ns ? ns->m.find(node) : decltype(ns->m.end()){};
    if (!ns || it == ns->m.end()) return false;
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
    {
        std::lock_guard lock(g_mu);
        edit_locked(key, [&](Levels& lv) {
            Levels next;
            for (uint32_t i = 0; i < n; ++i) {
                auto it = ns ? ns->m.find(in[i].node) : decltype(ns->m.end()){};
                if (!ns || it == ns->m.end() || !in[i].level) continue;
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
    }
    if (world == KILN_WORLD_SERVER) {
        std::lock_guard wait(g_wait_mu);
        if (n > 0 || g_recorded.count(key)) {
            g_shadow_given.insert(key);
            g_has_recorded.store(true, std::memory_order_release);
        } else {
            g_shadow_given.erase(key);
        }
    }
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
    if (it == ls->m.end() || it->second.empty()) return KILN_OK;
    if (g_bridges_on.load(std::memory_order_acquire) && ns->native_graph && !ns->native_graph->nodes.empty() &&
        !ns->shadow_graph.nodes.empty()) {
        uint8_t masks[32];
        if (read_masks(ui, masks)) {
            std::unordered_set<uint32_t> taken_shadow;
            for (const auto& [sid, lv] : it->second)
                if (lv && sid != without) taken_shadow.insert(sid);
            *ok = repair::connected_all_masks(*ns->native_graph, ns->shadow_graph, masks, taken_shadow) ? 1 : 0;
            return KILN_OK;
        }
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
    g_cost_wait.store(on != 0);  // login_waits also needs the shadow hooks (g_level)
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
    if (factor < 1.0f) g_cost_wait.store(true);  // records will exist: every later join check waits for its player's
    {
        std::lock_guard lock(g_mu);
        cost_edit_locked(key_of(world, e), [&](CostEntry& c) {
            if (c.factor == factor) return false;
            c.factor = factor;
            return true;
        });
    }
    sync_shadow_hooks();
    if (!g_level.load(std::memory_order_acquire)) return KILN_ERR_UNAVAILABLE;  // the hooks did not arm (why_off)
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
    if (n) g_cost_wait.store(true);
    {
        std::lock_guard lock(g_mu);
        cost_edit_locked(key_of(world, e), [&](CostEntry& c) {
            c.ledger.assign(rows.data(), rows.size());
            return true;
        });
    }
    sync_shadow_hooks();
    if (!g_level.load(std::memory_order_acquire)) return KILN_ERR_UNAVAILABLE;  // the hooks did not arm (why_off)
    // the player's record is in: their join check may judge the tree (login_waits)
    std::lock_guard wait(g_wait_mu);
    g_given.insert(key_of(world, e));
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
    {
        std::lock_guard lock(g_mu);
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
    }
    sync_shadow_hooks();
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
