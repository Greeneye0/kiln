// SPDX-License-Identifier: MIT
// gate: binder playerState (level, experience, skill points and nodes; submit is a front-end that tells the Gate)
// kiln.progression: level, experience, skill tree and skill points of the players in game (kiln_progression.h;
// evidence docs/re/progression.md, symbols sigdb/symbols/server.d/progression.json).
//
//  - Reads (Pre, tick thread): the player's Level / Experience attributes through the game's attribute lookup, the
//    skill points through the game's own sums (total = SkillPointsTotal, spent = SkillPointsSpent over the player's own
//    PlayerSkillsUi, or over masks rebuilt with the game's SkillUiRebuild while that component is behind
//    UnlockedSkillNodes), the skill-point knowledge through the game's knowledge blocks. A snapshot of every player in
//    game is taken every 8 steps; the diff gives the level / skills events. For that snapshot the sums are asked again only
//    when something they depend on changed, and every 320 steps for what other mods' hooks add (progression_kept.h). A read
//    somebody asks for (get, a request's result, a plan) always asks them.
//  - Writes: queued requests are applied by the program kiln_players_progression (kiln.world, write Experience, Level,
//    UnlockedSkillNodes; with PlayerState; host only) for its current entity, after MarkWritten, with the game's
//    functions: attribute formulas re-run like player_level does, nodes set with the game's SkillNodeSet, the tree
//    re-derived by player_skilltree (UnlockedSkillNodes.changeCount), knowledge pushed into KnowledgeTriggerQueue.
//  - Results are completed in Pre two steps after the change (the game's player_level / player_skilltree ran by then).
//  - Every call into the game is SEH-guarded; any fault turns that part off (logged), the server runs on.
#include "../owner_retire.h"
#include <windows.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <cstdarg>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <deque>
#include <mutex>
#include <set>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

#include "kiln_api.h"
#include "kiln_progression.h"
#include "../../core/src/entity_stamp.h"
#include "../skills/kiln_skills.h"
#include "../assets/kiln_assets_internal.h"  // carry_now (KILN_ASSET_PUT_GAME_LAYOUT, 0.2.0-dev.32.14)
#include "game_functions/gameplay.g.h"
#include "game_functions/items.g.h"
#include "game_functions/players.g.h"
#include "game_functions/respec.g.h"
#include "game_functions/skills.g.h"
#include "progression.h"
#include "progression_caches.h"
#include "progression_kept.h"
#include "progression_plan.h"
#include "progression_xp_tags.h"
#include "knowledge_points.h"
#include "progression_internal.h"
#include "gate_players.h"  // the Gate's playerState binder (lane G8)
#include "services/kiln_caps.h"
#include "services/kiln_world.h"

namespace kiln::progression {
namespace {
namespace gf = kiln::gate::functions;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnWorldApi* W = nullptr;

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
#define PI(...) logf(KILN_LOG_INFO, "progression: " __VA_ARGS__)
#define PW(...) logf(KILN_LOG_WARN, "progression: " __VA_ARGS__)

KilnStr kstr(const char* s) { return KilnStr{s, std::strlen(s)}; }

constexpr uint32_t fnv1a(std::string_view s, uint32_t h = 0x811c9dc5u) {
    for (unsigned char c : s) h = (h ^ c) * 0x1000193u;
    return h;
}
constexpr uint32_t ecs_hash(std::string_view name) { return fnv1a(name, fnv1a("keen::ecs::")); }

// ------------------------------------------------------------------------------------------------ the game ------
struct ResolvedFns {
    bool attr_find = false;
    bool recompute = false, recompute_need = false;
    bool xp_for_level = false;
    bool level_cap = false;
    bool per_level = false;
    bool node_by_id = false;
    bool reachable = false;
    bool node_set = false;
    bool ui_rebuild = false;
    bool connected = false;
    bool points_total = false;
    bool points_spent = false;
    bool know_index = false;
    bool know_ctx = false;
    bool know_push = false;
    bool emit = false;
    bool job_program = false;
    bool job_buffer = false;
    bool program_time = false;
    bool free_skills = false;  // respec.freeSkills (optional): the world's free-skills flag, as the game reads it
} F;

struct Layout {
    uint32_t attr_level = 0, attr_xp = 0, attr_pending = 0, attr_need = 0;
    uint32_t ev_xp = 0, ev_xp_size = 0;
    uint32_t xpe_player = 0, xpe_amount = 0, xpe_source = 0;  // XPGainedEvent's fields (players/xp_event.*)
    int64_t know_system = -1, know_single = -1, know_blocks = -1, know_valid = -1, know_data = -1, know_res = -1,
            know_points = -1, know_cap = -1, know_values = -1, know_stride = 0;
} L;

// Component layouts (reflection, docs/re/progression.md).
constexpr uint32_t kExperienceSize = 20, kLevelSize = 16, kUnlockedSize = 2316, kUiSize = 136;
constexpr size_t kU_Known = 0x4, kU_Levels = 0x804, kU_Version = 0x904, kU_Change = 0x908, kU_Count = 256;
constexpr size_t kUi_Levels = 0x20, kUi_Change = 0x84;
constexpr size_t kNodeSize = 0x8c, kN_UiPos = 0x4, kN_ActiveSkill = 0x28, kN_In = 0x78, kN_Out = 0x80, kN_Cost = 0x84,
                 kN_Type = 0x86, kN_Class = 0x87, kN_MaxLevel = 0x88, kN_LevelIndex = 0x89;
constexpr size_t kTreeResource = 0x20;  // g38_skilltree::SkillTree -> SkillTreeResource data (the game's sums read it)

const uint32_t H_EXPERIENCE = ecs_hash("Experience"), H_LEVEL = ecs_hash("Level"),
               H_UNLOCKED = ecs_hash("UnlockedSkillNodes"), H_UI = ecs_hash("PlayerSkillsUi");

// What works (set in main / at the first world step; read anywhere).
std::atomic<bool> g_level_ok{false}, g_skills_ok{false}, g_know_ok{false}, g_events_ok{false};
std::atomic<bool> g_program_ok{false}, g_world_ok{false};
std::atomic<bool> g_xp_seen_ok{false}, g_xp_prog_ok{false};  // players.xp_gained resolved / its reader program accepted
std::string g_reason;  // guarded by g_mu
std::mutex g_mu;

// Singletons of the current server world (tick thread; the program reads them through its own slots).
struct World {
    uintptr_t world = 0;
    void* attr_reg = nullptr;
    void* balancing = nullptr;
    void* tree = nullptr;
    void* knowledge = nullptr;
    void* queue = nullptr;
    bool looked = false;
} g_w;

// The static tree and the skill-point knowledge, read once per world.
std::vector<KilnSkillNode> g_tree;  // guarded by g_mu
struct KnowEntry {
    uint32_t id;
    uint8_t amount;
};
std::vector<KnowEntry> g_know;  // tick thread + program (read only after setup)
ProgressionCaches g_balance;
std::atomic<uint32_t> g_know_plus1{0};

void set_reason(const char* fmt, ...) {
    char buf[160];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    std::lock_guard lock(g_mu);
    if (!g_reason.empty()) g_reason += "; ";
    g_reason += buf;
    if (g_reason.size() > 150) g_reason.resize(150);
}

// ------------------------------------------------------------------------------------------------ guarded calls --
// No C++ objects with destructors in these functions (__try).
bool g_memcpy(void* dst, const void* src, size_t n) {
    if (!src) return false;
    __try {
        std::memcpy(dst, src, n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// Adds `n` bytes of game memory to a fingerprint; false: unreadable (the fingerprint is then no use).
bool g_print(kept::Print& out, const void* p, size_t n) {
    if (!p) return false;
    __try {
        out.bytes(p, n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// The u32 storage word of attribute `id` in an attribute component, or nullptr.
uint32_t* attr_slot(void* comp, uint32_t id, void* reg) {
    if (!comp || !reg || !F.attr_find) return nullptr;
    alignas(8) uint8_t out[16] = {};
    if (!gf::items::attrFind::call(g_owner, out, id, reg).ok()) return nullptr;
    __try {
        if (out[0] != 0) return nullptr;
        const uint8_t* info = *reinterpret_cast<uint8_t* const*>(out + 8);
        auto* c = static_cast<uint8_t*>(comp);
        if (!info || *reinterpret_cast<const uint32_t*>(info) != *reinterpret_cast<const uint32_t*>(c)) return nullptr;
        if (!(c[6] & 1)) return nullptr;  // not initialised
        const uint16_t slot = *reinterpret_cast<const uint16_t*>(info + 0xc);
        if (slot >= c[7]) return nullptr;  // storageCount
        return reinterpret_cast<uint32_t*>(c + *reinterpret_cast<const uint16_t*>(c + 4) + slot * 4u);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return nullptr;
    }
}

bool g_recompute_u32(void* comp, void* reg) {
    return F.recompute && gf::players::attrRecompute::call(g_owner, comp, reg).ok();
}

bool g_recompute_need(void* comp, void* reg) {
    return F.recompute_need && gf::items::attrChanged::call(g_owner, comp, reg).ok();
}

bool g_xp_for_level(uint32_t level, void* bal, uint32_t* out) {
    const auto r = gf::players::xpForLevel::call(g_owner, level, bal);
    if (!r.ok()) return false;
    *out = r.value;
    return true;
}

bool g_level_cap(void* bal, uint32_t* out) {
    const auto r = gf::players::levelCap::call(g_owner, bal);
    if (!r.ok()) return false;
    *out = r.value;
    return true;
}

bool g_per_level(void* bal, uint32_t* out) {
    const auto r = gf::players::skillPointsPerLevel::call(g_owner, bal);
    if (!r.ok()) return false;
    *out = r.value;
    return true;
}

uint8_t* g_node(uint32_t id, void* tree) {
    if (!F.node_by_id || !tree) return nullptr;
    const auto r = gf::skills::nodeById::call(g_owner, id, tree);
    return r.ok() ? static_cast<uint8_t*>(r.value) : nullptr;
}

// result: 0 false, 1 true, -1 fault
int g_reachable(uint32_t id, const void* ui, void* tree) {
    const auto r = gf::skills::reachable::call(g_owner, id, const_cast<void*>(ui), tree);
    return r.ok() ? (r.value ? 1 : 0) : -1;
}
int g_node_set(uint32_t id, void* unlocked, bool unlock, void* tree) {
    const auto r = gf::skills::nodeSet::call(g_owner, id, unlocked, unlock, tree);
    return r.ok() ? (r.value ? 1 : 0) : -1;
}
int g_ui_rebuild(void* ui, const void* unlocked, void* tree) {
    const auto r = gf::players::skillUiRebuild::call(g_owner, ui, const_cast<void*>(unlocked), tree);
    return r.ok() ? (r.value ? 1 : 0) : -1;
}
int g_connected(const void* ui, void* tree) {
    const auto r = gf::players::skillTreeConnected::call(g_owner, const_cast<void*>(ui), tree);
    return r.ok() ? (r.value ? 1 : 0) : -1;
}
// -1 fault, -2 the game answered an error
int64_t g_points_total(void* know, void* bal, uint32_t level, uint32_t entity) {
    alignas(8) uint8_t out[16] = {};
    if (!gf::players::skillPointsTotal::call(g_owner, out, know, bal, level, entity).ok()) return -1;
    if (out[0] != 0) return -2;
    return *reinterpret_cast<const uint32_t*>(out + 8);
}
// The world's free-skills flag through the game's own function (respec.freeSkills): 1 on, 0 off, -1 not read (it did not
// resolve on this build, or faulted).
int g_free_skills() {
    if (!F.free_skills) return -1;
    const auto r = gf::respec::freeSkills::call(g_owner);
    return r.ok() ? (r.value ? 1 : 0) : -1;
}
int64_t g_points_spent(const void* ui, void* tree) {
    const auto r = gf::skills::pointsSpent::call(
        g_owner, const_cast<void*>(ui), const_cast<uint8_t*>(static_cast<const uint8_t*>(ui) + kUi_Levels), tree);
    return r.ok() ? r.value : -1;
}
// 1 owned, 0 not owned, -1 fault / no block
int g_know_owned(const uint8_t* block, uint32_t id) {
    const auto idx_r = gf::players::knowledgeIndex::call(g_owner, const_cast<uint8_t*>(block), &id);
    if (!idx_r.ok()) return -1;
    __try {
        const uint64_t i = idx_r.value;
        const uint64_t cap = *reinterpret_cast<const uint64_t*>(block + L.know_cap);
        if (i >= cap) return 0;
        const uint64_t* values = *reinterpret_cast<uint64_t* const*>(block + L.know_values);
        return static_cast<uint32_t>(values[i]) != 0 ? 1 : 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return -1;
    }
}
bool g_know_push(void* queue, uint32_t id, uint32_t entity) {
    const auto ctx_r = gf::players::knowledgePlayerContext::call(g_owner, entity);
    if (!ctx_r.ok()) return false;
    alignas(8) uint8_t op[16] = {};
    std::memcpy(op, &id, 4);  // KnowledgeUnlockOperation {id, type Bool (0), value 1} + the player's context
    const uint32_t value = 1;
    std::memcpy(op + 8, &value, 4);
    const uint32_t ctx = ctx_r.value;
    std::memcpy(op + 12, &ctx, 4);
    const auto push_r = gf::players::knowledgeQueuePush::call(g_owner, queue, op);
    return push_r.ok() && push_r.value;
}
void* g_emit(void* job, uint32_t hash, uint32_t size) {
    const auto buf_r = gf::gameplay::jobEventBuffer::call(g_owner, job);
    const auto pid_r = gf::gameplay::jobProgramId::call(g_owner, job);
    if (!buf_r.ok() || !pid_r.ok()) return nullptr;
    const auto r = gf::gameplay::emitEvent::call(g_owner, buf_r.value, hash, size, pid_r.value);
    return r.ok() ? r.value : nullptr;
}
int64_t g_time(void* ctx) {
    if (!F.program_time) return 0;
    int64_t t = 0;
    const auto r = gf::gameplay::programTime::call(g_owner, ctx, &t);
    if (!r.ok()) return 0;
    __try {
        return r.value ? *static_cast<const int64_t*>(r.value) : t;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return 0;
    }
}

// ------------------------------------------------------------------------------------------------ setup ---------
bool constant(const char* name, int64_t* out) { return g_api->constant(kstr(name), out) == KILN_OK; }

// The player's knowledge block (the layout of the game's KnowledgePoints sum), or nullptr.
const uint8_t* know_block(void* knowledge, KilnEntity entity) {
    if (!g_know_ok || !knowledge || entity == 0 || entity > 64) return nullptr;
    uintptr_t sys = 0, blocks = 0;
    uint8_t single = 0, valid = 0;
    if (!g_memcpy(&sys, static_cast<uint8_t*>(knowledge) + L.know_system, 8) || !sys) return nullptr;
    if (!g_memcpy(&single, reinterpret_cast<void*>(sys + L.know_single), 1) ||
        !g_memcpy(&blocks, reinterpret_cast<void*>(sys + L.know_blocks), 8) || !blocks)
        return nullptr;
    const uintptr_t block = blocks + (single ? 0u : entity - 1u) * static_cast<uintptr_t>(L.know_stride);
    if (!g_memcpy(&valid, reinterpret_cast<void*>(block + L.know_valid), 1) || !valid) return nullptr;
    return reinterpret_cast<const uint8_t*>(block);
}

// Same ABI and inputs as players/KnowledgePoints, but the accumulator is 32 bits. No cache or allocation: every
// call reads the table the world's knowledge system captured (including Kiln's served resource copy).
// When Kiln serves that copy (a knowledge layer, an edit of the registry's knowledge.skillPoints), kiln.assets keeps it in
// step with the game's own copy, where another mod's writes land (kiln_assets.h KILN_ASSET_PUT_GAME_LAYOUT): the sum asks
// kiln.assets for the reward table first (kiln.internal.assets carry_now), so an amount another mod wrote just before
// (UTL's skill points per root and well, set by its DLL right before the game's join check) counts at once, not at the
// next 250 ms pass. It also declares the amounts numeric scalars (kiln.internal.assets carry_scalars, once per copy): where
// kiln.types has no map of the resource's type, kiln.assets carries only declared ranges. A copy kiln.assets does not carry:
// nothing happens.
struct KnowledgePointsResult { uint8_t error, padding[3]; uint32_t reserved, value; };
// Process-resident subscription handle with a trivial destructor: explicit reset() unsubscribes on re-init/tests,
// while DLL_PROCESS_DETACH never calls back into kiln-core under the loader lock.
struct ManualSub {
    const KilnGateFunctionsApi* api = nullptr;
    KilnHandle handle = 0;
    void assign(const KilnGateFunctionsApi* a, gf::Subscription&& s) noexcept {
        reset();
        if (s.ok()) { api = a; handle = s.detach(); }
    }
    void reset() noexcept {
        if (api && handle && api->unsubscribe) api->unsubscribe(handle);
        api = nullptr;
        handle = 0;
    }
    explicit operator bool() const noexcept { return handle != 0; }
};
ManualSub g_knowledge_hook;
int64_t g_reward_amount = -1, g_reward_stride = -1;
std::atomic<const KilnAssetsInternalApi*> g_assets_internal{nullptr};
std::atomic<const uint8_t*> g_rewards_declared{nullptr};  // the copy whose reward amounts were declared scalars last
void find_assets_internal() {  // from setup_world: every service DLL is loaded by then
    if (g_assets_internal.load(std::memory_order_acquire) || !g_api || !g_api->service) return;
    const auto* x = static_cast<const KilnAssetsInternalApi*>(g_api->service(kstr(KILN_ASSETS_INTERNAL_SERVICE), KILN_ASSETS_INTERNAL_VERSION));
    if (x && x->header.version == KILN_ASSETS_INTERNAL_VERSION &&
        x->header.size >= offsetof(KilnAssetsInternalApi, carry_now) + sizeof(void*) && x->carry_now)
        g_assets_internal.store(x, std::memory_order_release);
}
void* hk_knowledge_points(KnowledgePointsResult* out, const uint8_t* sys, const uint32_t* entity) {
    if (!out) return nullptr;
    __try {
        out->reserved = out->value = 0;
        out->error = 1;
        if (!sys) return out;
        const bool single = sys[L.know_single] != 0;
        if (!single && (!entity || !*entity)) return out;
        const auto* blocks = *reinterpret_cast<const uint8_t* const*>(sys + L.know_blocks);
        if (!blocks) return out;
        const uint32_t slot = single ? 0 : *entity - 1;
        const uint8_t* block = blocks + size_t{slot} * L.know_stride;
        if (!block[L.know_valid]) return out;
        const auto* data = *reinterpret_cast<const uint8_t* const*>(sys + L.know_data);
        if (!data) return out;
        const auto* res = *reinterpret_cast<const uint8_t* const*>(data + L.know_res);
        uint32_t sum = 0;
        if (res) {
            const auto* header = res + L.know_points;
            const int32_t rel = *reinterpret_cast<const int32_t*>(header);
            const uint32_t count = *reinterpret_cast<const uint32_t*>(header + sizeof(int32_t));
            if (count && !rel) return out;
            const auto* rewards = header + rel;
            if (count && rewards >= res)
                if (const KilnAssetsInternalApi* carry = g_assets_internal.load(std::memory_order_acquire)) {
                    if (carry->header.size >= offsetof(KilnAssetsInternalApi, carry_scalars) + sizeof(void*) && carry->carry_scalars &&
                        g_rewards_declared.load(std::memory_order_acquire) != res &&
                        carry->carry_scalars(res, static_cast<size_t>(rewards - res) + static_cast<size_t>(g_reward_amount), 1,
                                             static_cast<size_t>(g_reward_stride), count))
                        g_rewards_declared.store(res, std::memory_order_release);  // ready only after a successful declaration
                    carry->carry_now(res, static_cast<size_t>(rewards - res), size_t{count} * static_cast<size_t>(g_reward_stride));
                }
            const uint64_t cap = *reinterpret_cast<const uint64_t*>(block + L.know_cap);
            const auto* values = *reinterpret_cast<const uint64_t* const*>(block + L.know_values);
            if (count && cap && !values) return out;
            for (uint32_t i = 0; i < count; ++i) {
                const auto* reward = rewards + size_t{i} * g_reward_stride;
                const auto* id = reinterpret_cast<const uint32_t*>(reward);
                const auto idx_r = gf::players::knowledgeIndex::call(
                    g_owner, const_cast<uint8_t*>(block), const_cast<uint32_t*>(id));
                // A lookup that faulted fails the whole sum (error 1, value 0), as it did under this guard before: a
                // short sum with error 0 would make the join check see fewer points than the character spent.
                if (!idx_r.ok()) return out;
                if (idx_r.value < cap && static_cast<uint32_t>(values[idx_r.value]))
                    sum += reward[g_reward_amount];
            }
        }
        out->value = sum;
        out->error = 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        out->reserved = out->value = 0;
        out->error = 1;
    }
    return out;
}

// Reads the static tree and the skill-point knowledge of the world; checks them against the game's own lookups.
void setup_world() {
    const uintptr_t world = g_api->server_world();
    if (!world) return;
    find_assets_internal();
    if (g_w.looked && g_w.world == world) return;
    g_w = World{};
    g_w.world = world;
    g_w.looked = true;
    g_w.attr_reg = reinterpret_cast<void*>(g_api->singleton(world, kstr("impact::AttributeRegistry")));
    g_w.balancing = reinterpret_cast<void*>(g_api->singleton(world, kstr("BalancingRegistry")));
    g_w.tree = reinterpret_cast<void*>(g_api->singleton(world, kstr("g38_skilltree::SkillTree")));
    g_w.knowledge = reinterpret_cast<void*>(g_api->singleton(world, kstr("G38Knowledge")));
    g_w.queue = reinterpret_cast<void*>(g_api->singleton(world, kstr("KnowledgeTriggerQueue")));
    g_world_ok = g_w.attr_reg && g_w.balancing;
    if (!g_world_ok) {
        set_reason("singletons AttributeRegistry/BalancingRegistry not found");
        g_level_ok = g_skills_ok = g_know_ok = false;
        PW("the server world has no AttributeRegistry/BalancingRegistry: progression is off");
        return;
    }
    uint32_t cap = 0, per = 0, need1 = 0;
    if (g_level_ok && (!g_level_cap(g_w.balancing, &cap) || cap == 0 || cap > 1000 ||
                       !g_xp_for_level(1, g_w.balancing, &need1) || need1 == 0)) {
        set_reason("the level cap / experience table did not read (cap %u, need(1) %u)", cap, need1);
        g_level_ok = false;
    }
    // The tree: every node of the resource must be the node the game's lookup returns for its id.
    std::vector<KilnSkillNode> tree;
    if (g_skills_ok && !g_w.tree) {
        set_reason("singleton g38_skilltree::SkillTree not found");
        g_skills_ok = false;
    }
    if (g_skills_ok) {
        uintptr_t res = 0;
        int32_t rel = 0;
        uint32_t count = 0;
        bool ok = g_memcpy(&res, static_cast<uint8_t*>(g_w.tree) + kTreeResource, 8) && res &&
                  g_memcpy(&rel, reinterpret_cast<void*>(res), 4) && g_memcpy(&count, reinterpret_cast<void*>(res + 4), 4) &&
                  rel != 0 && count > 0 && count <= 4096;
        uint32_t mismatch = 0;
        if (ok) {
            const uintptr_t base = res + static_cast<intptr_t>(rel);
            for (uint32_t i = 0; i < count && ok; ++i) {
                uint8_t n[kNodeSize];
                if (!g_memcpy(n, reinterpret_cast<void*>(base + i * kNodeSize), kNodeSize)) {
                    ok = false;
                    break;
                }
                KilnSkillNode s{};
                std::memcpy(&s.id, n, 4);
                std::memcpy(&s.ui_x, n + kN_UiPos, 4);
                std::memcpy(&s.ui_y, n + kN_UiPos + 4, 4);
                std::memcpy(&s.active_skill_unlock, n + kN_ActiveSkill, 4);
                std::memcpy(&s.cost, n + kN_Cost, 2);
                s.type = n[kN_Type];
                s.class_alignment = n[kN_Class];
                s.max_level = n[kN_MaxLevel];
                s.level_index = n[kN_LevelIndex];
                uint32_t in = 0, out = 0;
                std::memcpy(&in, n + kN_In + 4, 4);
                std::memcpy(&out, n + kN_Out + 4, 4);
                s.incoming = static_cast<uint8_t>(std::min<uint32_t>(in, 255));
                s.outgoing = static_cast<uint8_t>(std::min<uint32_t>(out, 255));
                s.index = i;
                if (reinterpret_cast<uintptr_t>(g_node(s.id, g_w.tree)) != base + i * kNodeSize) ++mismatch;
                tree.push_back(s);
            }
        }
        if (!ok || mismatch) {
            set_reason("the skill tree did not match the game's node lookup (%u of %zu)", mismatch, tree.size());
            g_skills_ok = false;
            tree.clear();
        }
        if (g_skills_ok && !g_per_level(g_w.balancing, &per)) {
            set_reason("skill points per level did not read");
            g_skills_ok = false;
        }
    }
    g_balance.initialize({cap, per});
    // Skill-point knowledge (GameKnowledgeResource.skillPoints) through the knowledge system the game's sum reads.
    std::vector<KnowEntry> know;
    if (g_know_ok && (!g_w.knowledge || !g_w.queue)) {
        set_reason("singletons G38Knowledge/KnowledgeTriggerQueue not found");
        g_know_ok = false;
    }
    if (g_know_ok) {
        uintptr_t sys = 0, data = 0, res = 0;
        int32_t rel = 0;
        uint32_t count = 0;
        bool ok = g_memcpy(&sys, static_cast<uint8_t*>(g_w.knowledge) + L.know_system, 8) && sys &&
                  g_memcpy(&data, reinterpret_cast<void*>(sys + L.know_data), 8) && data &&
                  g_memcpy(&res, reinterpret_cast<void*>(data + L.know_res), 8) && res &&
                  g_memcpy(&rel, reinterpret_cast<void*>(res + L.know_points), 4) &&
                  g_memcpy(&count, reinterpret_cast<void*>(res + L.know_points + 4), 4) && count <= 4096;
        if (ok && rel && count) {
            const uintptr_t base = res + L.know_points + static_cast<intptr_t>(rel);
            for (uint32_t i = 0; i < count && ok; ++i) {
                uint8_t e[8];
                ok = g_memcpy(e, reinterpret_cast<void*>(base + i * 8u), 8);
                KnowEntry k{};
                std::memcpy(&k.id, e, 4);
                k.amount = e[4];
                if (ok && k.id) know.push_back(k);
            }
        }
        if (!ok || know.empty()) {
            set_reason("the skill-point knowledge list did not read");
            g_know_ok = false;
            know.clear();
        }
    }
    uint32_t plus1 = 0, sum = 0;
    for (const KnowEntry& k : know) {
        plus1 += k.amount == 1;
        sum += k.amount;
    }
    g_know_plus1 = plus1;
    {
        std::lock_guard lock(g_mu);
        g_tree = std::move(tree);
    }
    g_know = std::move(know);
    uint32_t need[6] = {};
    for (uint32_t i = 1; i <= 5 && g_level_ok; ++i) g_xp_for_level(i, g_w.balancing, &need[i]);
    uint32_t need_cap = 0;
    if (g_level_ok) g_xp_for_level(cap, g_w.balancing, &need_cap);
    PI("world %p: level %s (cap %u; experience per level 1..5: %u %u %u %u %u, at the cap %u), skills %s (%zu nodes, "
       "%u points per level), skill-point knowledge %s (%zu entries, %u of them +1, %u points in all)",
       reinterpret_cast<void*>(world), g_level_ok ? "on" : "OFF", cap, need[1], need[2], need[3], need[4], need[5],
       need_cap, g_skills_ok ? "on" : "OFF", g_tree.size(), per, g_know_ok ? "on" : "OFF", g_know.size(), plus1, sum);
}

// ------------------------------------------------------------------------------------------------ reading -------
// Lab: one player-template entity counts as a player in game (lab_player), so tests can reach apply_skill without a client.
std::atomic<KilnEntity> g_lab_player{0};
bool playing(KilnEntity e) { return kiln::players::in_game(e) || (e != 0 && e == g_lab_player.load(std::memory_order_relaxed)); }
// The character's stay on an entity: an entity is a player slot's, so the next character to join can have the same one a step
// later. 0: the lab's player, which kiln.players does not know
uint64_t session_of(KilnEntity e) {
    KilnPlayer p{};
    p.size = sizeof p;
    return kiln::players::get(e, &p) ? entitystamp::player(p.handle, p.joined_step) : 0;
}

// kiln.skills' shadow table (nodes past the game's caps; loaded after this DLL, so looked up on first use). Their levels
// are not in UnlockedSkillNodes, and the sums here can run on scratch masks the shadow hooks can't attribute to a player, so
// without this the player's points ignore them, /skill lock can't see them and a respec leaves them.
const KilnSkillsApi* shadow_api() {
    static const KilnSkillsApi* s = nullptr;
    if (s) return s;
    const auto* t = static_cast<const KilnSkillsApi*>(g_api->service(kstr(KILN_SKILLS_SERVICE), 1));
    // the members up to cost_forget (0.2.30); cost_unlock (unlock-pricing) is checked where it is used
    if (!t || t->header.size < offsetof(KilnSkillsApi, cost_unlock) || !t->shadow_on || !t->shadow_on()) return nullptr;
    s = t;
    return s;
}

// While alive, the game's skill functions on this thread count this player's shadow nodes on any masks.
class ShadowScope {
public:
    explicit ShadowScope(KilnEntity e) : s_(shadow_api()) {
        if (s_) s_->shadow_scope(KILN_WORLD_SERVER, e);
    }
    ~ShadowScope() {
        if (s_) s_->shadow_scope(0, 0);
    }
    ShadowScope(const ShadowScope&) = delete;
    ShadowScope& operator=(const ShadowScope&) = delete;

private:
    const KilnSkillsApi* s_;
};

// kiln#393: while alive, forced unlocks and unlearn-undos skip GameNodeUnlockingEvent and pool checks.
class ForceUnlockScope {
public:
    explicit ForceUnlockScope(bool on) : s_(on ? shadow_api() : nullptr) {
        if (s_ && s_->header.size >= offsetof(KilnSkillsApi, unlock_force_scope) + sizeof s_->unlock_force_scope &&
            s_->unlock_force_scope)
            s_->unlock_force_scope(1);
        else
            s_ = nullptr;
    }
    ~ForceUnlockScope() {
        if (s_) s_->unlock_force_scope(0);
    }
    ForceUnlockScope(const ForceUnlockScope&) = delete;
    ForceUnlockScope& operator=(const ForceUnlockScope&) = delete;

private:
    const KilnSkillsApi* s_;
};

// unlock-pricing (owner 12-02, "the way the game does"): what Kiln's unlock of one level of `id` charges the player: what
// the game's own unlock charges under their rules (kiln.skills cost_unlock: the node's price less the PlayerRules.SkillCost
// discount the game's Reachable hook would note, by the hook's own rule). `note`: Kiln's unlock is about to take it, so the
// discount is noted for the NodeSet that follows (inside this player's ShadowScope), which records the level as the game's
// unlock does. Without kiln.skills' cost member or hooks: the game's price, as the game's own unlock pays then too.
uint32_t unlock_price(KilnEntity e, uint32_t id, uint16_t game_price, void* tree, bool note) {
    const KilnSkillsApi* s = shadow_api();
    if (!s || s->header.size < offsetof(KilnSkillsApi, cost_unlock) + sizeof s->cost_unlock || !s->cost_unlock) return game_price;
    uint32_t paid = game_price;
    return s->cost_unlock(KILN_WORLD_SERVER, e, id, tree, note ? 1 : 0, &paid) == KILN_OK ? paid : game_price;
}

uint32_t shadow_taken(KilnEntity e) {
    const KilnSkillsApi* s = shadow_api();
    uint32_t n = 0;
    if (s) s->shadow_get(KILN_WORLD_SERVER, e, nullptr, 0, &n);
    return n;
}

struct Comps {
    void* exp = nullptr;
    void* level = nullptr;
    void* unlocked = nullptr;
    void* ui = nullptr;  // the game's PlayerSkillsUi: the sums read it while it is in step with unlocked (masks_current)
};

bool comps_of(KilnEntity e, Comps* c) {
    if (!W) return false;
    uint32_t n = 0;
    c->exp = const_cast<void*>(W->component(e, H_EXPERIENCE, &n));
    if (c->exp && n != kExperienceSize) c->exp = nullptr;
    c->level = const_cast<void*>(W->component(e, H_LEVEL, &n));
    if (c->level && n != kLevelSize) c->level = nullptr;
    c->unlocked = const_cast<void*>(W->component(e, H_UNLOCKED, &n));
    if (c->unlocked && n != kUnlockedSize) c->unlocked = nullptr;
    c->ui = const_cast<void*>(W->component(e, H_UI, &n));
    if (c->ui && n != kUiSize) c->ui = nullptr;
    return c->exp && c->level;
}

uint32_t read_u32(const uint32_t* p) {
    uint32_t v = 0;
    g_memcpy(&v, p, 4);
    return v;
}

// One read with explicit singletons (the program passes its own slots; Pre passes g_w).
struct Ctx {
    void* reg;
    void* bal;
    void* tree;
    void* know;
};

// ---- the game's answers, kept while nothing they depend on changed (progression_kept.h) ----
struct SkillAnswer {
    uint32_t spent = 0, nodes = 0;
    bool ok = false;  // false: the game gave no answer for these inputs (a node its tree does not know)
};
struct PointsAnswer {
    uint32_t total = 0, givable = 0;
    bool has_total = false, has_givable = false;
};
// The player's unlock list and the game's masks of it (PlayerSkillsUi), as the sums read them.
struct TreeSeen {
    uint64_t list = 0, masks = 0;  // fingerprints: the learned nodes and their levels in any order; the whole PlayerSkillsUi
    uint8_t list_change = 0, masks_change = 0;
    bool set_up = false, has_masks = false;
};
struct PlayerKept {
    uint64_t session = 0;  // whose answers these are (session_of)
    TreeSeen current;      // when the masks were last known to be the list's (masks_current)
    kept::Kept<SkillAnswer> skills;
    kept::Kept<PointsAnswer> points;
};
std::array<PlayerKept, 65> g_kept{};  // by entity (1..64), tick thread
struct Asked {  // tick thread, this world: for one kiln.log line at its end
    uint64_t samples = 0, spent = 0, total = 0, rebuilt = 0;
    uint64_t requested = 0;  // reads for a mod, a request or a plan: they always ask
} g_asked;

// What every player's answers depend on: the world's skill tree (another mod or a tree edit may write a price in place) and
// the skill-point rewards. 0: unreadable, nothing is kept.
struct WorldPrint {
    uint64_t tree = 0, rewards = 0;
};
WorldPrint print_world(const Ctx& x) {
    WorldPrint w;
    uintptr_t res = 0;
    int32_t rel = 0;
    uint32_t count = 0;
    int32_t head[2] = {};  // the node list's header as setup_world reads it: relative start, count
    if (g_skills_ok && x.tree && g_memcpy(&res, static_cast<uint8_t*>(x.tree) + kTreeResource, 8) && res &&
        g_memcpy(head, reinterpret_cast<void*>(res), sizeof head) && head[0] && head[1] > 0 && head[1] <= 4096) {
        rel = head[0], count = static_cast<uint32_t>(head[1]);
        kept::Print p;
        p.add(reinterpret_cast<uintptr_t>(x.tree)), p.add(res), p.add(count);
        if (g_print(p, reinterpret_cast<void*>(res + static_cast<intptr_t>(rel)), size_t{count} * kNodeSize)) w.tree = p.value();
    }
    uintptr_t sys = 0, data = 0;
    if (g_know_ok && x.know && g_memcpy(&sys, static_cast<uint8_t*>(x.know) + L.know_system, 8) && sys &&
        g_memcpy(&data, reinterpret_cast<void*>(sys + L.know_data), 8) && data &&
        g_memcpy(&res, reinterpret_cast<void*>(data + L.know_res), 8) && res &&
        g_memcpy(&rel, reinterpret_cast<void*>(res + L.know_points), 4) &&
        g_memcpy(&count, reinterpret_cast<void*>(res + L.know_points + 4), 4) && rel && count && count <= 4096) {
        kept::Print p;
        p.add(sys), p.add(res), p.add(count);
        if (g_print(p, reinterpret_cast<void*>(res + L.know_points + static_cast<intptr_t>(rel)), size_t{count} * 8)) w.rewards = p.value();
    }
    return w;
}

// Only what the game's rebuild and sum read (server 27410843: 0x93ef60, 0x933be0): not the nodes' running effects (activeSkillImpacts) nor
// the version of the client's last request, which move without a skill changing. In any order: an unlearn that is taken back
// can put its node into another slot.
bool see_tree(const Comps& c, TreeSeen* out) {
    uint8_t u[kUnlockedSize], ui[kUiSize];
    if (!g_memcpy(u, c.unlocked, sizeof u)) return false;
    out->set_up = u[0] != 0;
    out->list_change = u[kU_Change];
    out->list = 0;
    for (size_t i = 0; i < kU_Count; ++i) {
        uint32_t id;
        std::memcpy(&id, u + kU_Known + i * 4, 4);
        if (!id) continue;
        kept::Print one;
        one.add(uint64_t{id} << 8 | u[kU_Levels + i]);
        out->list += one.value();
    }
    out->has_masks = c.ui != nullptr;
    if (!c.ui) return true;
    if (!g_memcpy(ui, c.ui, sizeof ui)) return false;
    out->masks_change = ui[kUi_Change];
    kept::Print p;
    p.bytes(ui, sizeof ui);
    out->masks = p.value();
    return true;
}

// The player's part of the skill sum: the unlock list, the game's masks of it, and kiln.skills' levels and cost records.
uint64_t print_skills(KilnEntity e, const TreeSeen& t, const WorldPrint& w) {
    if (!w.tree) return 0;
    kept::Print p;
    p.add(w.tree), p.add(t.list), p.add(t.masks);
    p.add(uint64_t{t.list_change} << 2 | uint64_t{t.set_up} << 1 | uint64_t{t.has_masks});
    if (const KilnSkillsApi* s = shadow_api()) {
        KilnSkillsShadowEntry entries[256];
        uint32_t n = 0;
        if (s->shadow_get(KILN_WORLD_SERVER, e, entries, 256, &n) != KILN_OK || n > 256) return 0;
        uint64_t sum = 0;  // the table has no order of its own
        for (uint32_t i = 0; i < n; ++i) {
            kept::Print one;
            one.add(uint64_t{entries[i].node} << 8 | entries[i].level);
            sum += one.value();
        }
        p.add(n), p.add(sum);
        p.add(s->cost_seq ? s->cost_seq() : 0);
    }
    return p.value();
}

// The player's part of the knowledge sum: the level, the points per level and the knowledge block's map. The lookup
// (KnowledgeIndex) reads the map's fields in front of and right behind the values pointer (occupancy, capacity, keys, count).
// kiln-game-value: not a game value: how far behind the values pointer Kiln compares; never read as a field, a wrong size only moves a re-read
constexpr int64_t kMapTail = 0x18;
uint64_t print_points(uint32_t level, const Ctx& x, KilnEntity e, const BalanceValues& balance, const WorldPrint& w) {
    if (!w.rewards) return 0;
    const uint8_t* block = know_block(x.know, e);
    uint64_t cap = 0;
    const void* values = nullptr;
    if (!block || !g_memcpy(&cap, block + L.know_cap, 8) || !g_memcpy(&values, block + L.know_values, 8) || cap > 0x10000) return 0;
    kept::Print p;
    p.add(w.rewards), p.add(level), p.add(balance.per_level), p.add(reinterpret_cast<uintptr_t>(x.bal));
    p.add(reinterpret_cast<uintptr_t>(block));
    if (!g_print(p, block, static_cast<size_t>(std::min(L.know_values + kMapTail, L.know_stride)))) return 0;
    if (cap && !g_print(p, values, static_cast<size_t>(cap) * 8)) return 0;
    return p.value();
}

// The game's own masks are the unlock list's: player_skilltree derives them again whenever the two change counts differ. Then
// the sum runs on that component, as the game's own calls do, and another mod's hook sees whose it is. A scratch copy is
// nobody's to such a hook (KR-HV2G: it took every one for a new player).
// Equal counts are not enough: a mod can change the list and leave its count alone. The game then keeps its old masks, and so
// would every read here, for good. So a list that changed while count and masks did not is ahead of the masks.
bool masks_current(const TreeSeen& now, PlayerKept* mine) {
    if (!now.has_masks || !now.set_up || now.list_change != now.masks_change) return false;
    if (!mine) return true;
    TreeSeen& was = mine->current;
    if (!was.has_masks || was.list_change != now.list_change || was.masks != now.masks) return was = now, true;
    return was.list == now.list;
}

// `rebuilt`: on a copy, for masks that are not current.
bool ask_skills(KilnEntity e, const Comps& c, const Ctx& x, bool rebuilt, SkillAnswer* out) {
    ShadowScope scope(e);
    alignas(8) uint8_t scratch[kUiSize] = {};
    const void* ui = c.ui;
    if (rebuilt) {
        if (g_ui_rebuild(scratch, c.unlocked, x.tree) != 1) return false;
        ui = scratch;
    }
    const int64_t spent = g_points_spent(ui, x.tree);
    uint64_t masks[4] = {};
    if (spent < 0 || !g_memcpy(masks, ui, sizeof masks)) return false;
    out->spent = static_cast<uint32_t>(spent);
    out->nodes = shadow_taken(e);
    for (const uint64_t m : masks) out->nodes += static_cast<uint32_t>(__builtin_popcountll(m));
    return out->ok = true;
}

// The points still to give: every skill-point knowledge the player does not own.
bool ask_givable(const Ctx& x, KilnEntity e, uint32_t* out) {
    const uint8_t* block = know_block(x.know, e);
    if (!block) return false;
    uint32_t givable = 0;
    for (const KnowEntry& k : g_know) {
        if (!k.amount) continue;
        const int o = g_know_owned(block, k.id);
        if (o < 0) return false;
        if (o == 0) givable += k.amount;
    }
    *out = givable;
    return true;
}

// How a read may use the kept answers (tick thread only). Without one it asks the game and keeps nothing.
struct Reuse {
    WorldPrint world;
    // ask the game whatever is kept, and keep the answers: every read but the sample. Who reads may have changed something a
    // moment ago that no fingerprint shows (points from its own hook, a reward amount kiln.assets carries inside the sum)
    bool ask = false;
};

KilnProgression read(KilnEntity e, const Comps& c, const Ctx& x, uint64_t step, const Reuse* reuse = nullptr) {
    KilnProgression p{};
    p.size = sizeof p;
    p.entity = e;
    p.step = step;
    const auto balance = g_balance.values();
    p.level_cap = balance.level_cap;
    p.points_per_level = balance.per_level;
    PlayerKept* mine = reuse && e >= 1 && e < g_kept.size() ? &g_kept[e] : nullptr;
    if (mine)
        if (const uint64_t session = session_of(e); mine->session != session) *mine = PlayerKept{}, mine->session = session;
    const bool sampled = mine && !reuse->ask;
    if (mine && !sampled) ++g_asked.requested;
    if (g_level_ok && c.level && c.exp) {
        uint32_t* lv = attr_slot(c.level, L.attr_level, x.reg);
        uint32_t* xp = attr_slot(c.exp, L.attr_xp, x.reg);
        uint32_t* pend = attr_slot(c.exp, L.attr_pending, x.reg);
        uint32_t* need = attr_slot(c.exp, L.attr_need, x.reg);
        if (lv && xp && pend && need) {
            p.level = read_u32(lv);
            p.experience = read_u32(xp);
            p.experience_pending = read_u32(pend);
            p.experience_needed = read_u32(need);
            p.flags |= KILN_PROG_HAS_LEVEL;
            if (p.level_cap && p.level >= p.level_cap) p.flags |= KILN_PROG_AT_CAP;
        }
    }
    const bool tree = g_skills_ok && c.unlocked && x.tree;
    if (tree) {
        TreeSeen seen;
        const bool read_ok = see_tree(c, &seen);
        const uint64_t print = mine && read_ok ? print_skills(e, seen, reuse->world) : 0;
        const bool rebuilt = !read_ok || !masks_current(seen, mine);
        const SkillAnswer* have = sampled ? mine->skills.find(print, step) : nullptr;
        SkillAnswer now;
        if (!have) {
            ask_skills(e, c, x, rebuilt, &now);
            have = &now;
            // no answer is kept too: the same inputs give none again, and each try could make a copy
            if (mine) mine->skills.keep(print, step, e, now);
            if (sampled) ++g_asked.spent, g_asked.rebuilt += rebuilt;
        }
        if (have->ok) {
            p.points_spent = have->spent;
            p.nodes = have->nodes;
            p.flags |= KILN_PROG_HAS_SKILLS;
        }
    }
    const bool want_total = tree && (p.flags & KILN_PROG_HAS_LEVEL) && x.know && p.level >= 1;
    if (want_total || g_know_ok) {
        const uint64_t print = mine ? print_points(want_total ? p.level : 0, x, e, balance, reuse->world) : 0;
        const PointsAnswer* have = sampled ? mine->points.find(print, step) : nullptr;
        PointsAnswer now;
        if (!have) {
            if (want_total) {
                ShadowScope scope(e);
                const int64_t total = g_points_total(x.know, x.bal, p.level, e);
                if (total >= 0) now.total = static_cast<uint32_t>(total), now.has_total = true;
            }
            if (g_know_ok) now.has_givable = ask_givable(x, e, &now.givable);
            if (sampled) g_asked.total += want_total;
            if (mine) {
                if (now.has_total == want_total && now.has_givable == g_know_ok) mine->points.keep(print, step, e, now);
                else mine->points.forget();
            }
            have = &now;
        }
        if (have->has_total) {
            p.points_total = have->total;
            p.points_from_level = balance.points_from_level(p.level);
            p.points_from_knowledge = p.points_total >= p.points_from_level ? p.points_total - p.points_from_level : 0;
            p.flags |= KILN_PROG_HAS_POINTS;
            if (p.flags & KILN_PROG_HAS_SKILLS) {
                p.points_available = static_cast<int32_t>(p.points_total) - static_cast<int32_t>(p.points_spent);
                if (p.points_available < 0) p.flags |= KILN_PROG_OVER_BUDGET;
            }
        }
        if (have->has_givable) {
            p.points_givable = have->givable;
            p.flags |= KILN_PROG_HAS_KNOWLEDGE;
        }
    }
    return p;
}

// ------------------------------------------------------------------------------------------------ requests ------
struct Pending {
    std::vector<uint32_t> reward_ids;  // accepted by the knowledge trigger queue, cleared when the request completes
    uint64_t id = 0;
    KilnOwner owner = 0;
    bool gate = false;  // the Gate's playerState binder asked (gate_players.cpp): not told to the Gate again
    KilnProgressionRequest req{};
    uint64_t submitted_step = 0, applied_step = 0;
    uint64_t session = 0;  // the character it was asked for (session_of)
    KilnProgressionResult res{};
    bool same_character() const { return playing(req.entity) && session_of(req.entity) == session; }
};

std::deque<Pending> g_queue;   // not applied yet (g_mu)
std::deque<Pending> g_applied; // applied by the program, completed in Pre (g_mu)
std::array<KilnProgressionResult, 64> g_results{};  // ring by request id (g_mu)
uint64_t g_next_id = 1;
std::atomic<uint64_t> g_step{0};
std::atomic<uint64_t> g_submitted{0}, g_applied_n{0}, g_failed{0}, g_updates{0};

void set_res_reason(KilnProgressionResult& r, const char* fmt, ...) {
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(r.reason, sizeof r.reason, fmt, ap);
    va_end(ap);
}

// ------------------------------------------------------------------------------------------------ events --------
std::array<KilnProgressionEvent, 1024> g_ring{};  // XP events come in bursts (a catch-up, a quest chain)
uint64_t g_seq = 0;  // g_mu
std::atomic<uint64_t> g_seq_pub{0};
struct SlotSeen {
    uint64_t session = 0;  // whose values these are (session_of)
    bool valid = false;
    uint32_t level = 0, spent = 0, nodes = 0;
    bool skills = false;
};
std::array<SlotSeen, 65> g_seen{};  // by entity (1..64), tick thread
std::array<KilnProgression, 65> g_snap{};  // by entity, g_mu
std::array<uint64_t, 65> g_snap_session{};  // whose values those are (session_of), g_mu

void push_event(uint32_t kind, KilnEntity e, uint32_t a, uint32_t b, uint64_t request) {
    std::lock_guard lock(g_mu);
    KilnProgressionEvent ev{};
    ev.seq = ++g_seq;
    ev.kind = kind;
    ev.entity = e;
    ev.step = g_step.load();
    ev.old_value = a;
    ev.new_value = b;
    ev.request = request;
    g_ring[ev.seq % g_ring.size()] = ev;
    g_seq_pub.store(g_seq);
}

// Diff against what was seen last for this player; records the snapshot.
void observe(const KilnProgression& p, uint64_t request) {
    if (p.entity == 0 || p.entity > 64) return;
    SlotSeen& s = g_seen[p.entity];
    if (const uint64_t session = session_of(p.entity); s.session != session) s = SlotSeen{}, s.session = session;
    const bool has_level = p.flags & KILN_PROG_HAS_LEVEL, has_skills = p.flags & KILN_PROG_HAS_SKILLS;
    if (s.valid && has_level && s.level != p.level) push_event(KILN_PROG_EVENT_LEVEL, p.entity, s.level, p.level, request);
    if (s.valid && has_skills && s.skills && s.spent != p.points_spent)
        push_event(KILN_PROG_EVENT_SKILLS, p.entity, s.spent, p.points_spent, request);
    if (has_level) {
        s.level = p.level;
        s.valid = true;
    }
    if (has_skills) {
        if (s.skills && (s.spent != p.points_spent || s.nodes != p.nodes)) kiln::gate_players::nodes_changed(p.entity);
        s.nodes = p.nodes;
        s.spent = p.points_spent;
        s.skills = true;
    }
    std::lock_guard lock(g_mu);
    g_snap[p.entity] = p, g_snap_session[p.entity] = s.session;
}

// ------------------------------------------------------------------------------------------------ the program ---
KilnHandle g_prog = 0;
int32_t s_exp = -1, s_level = -1, s_unlocked = -1, s_reg = -1, s_bal = -1, s_tree = -1, s_know = -1, s_queue = -1,
        s_ev = -1;
std::atomic<int> g_prog_logs{0};

void mark(KilnProgramCtx* ctx, const uint64_t* iter, int32_t slot) {
    if (slot >= 0 && iter[slot] && iter[slot + 5]) W->mark_written(ctx, &iter[slot]);
}

bool set_attr(void* comp, uint32_t id, void* reg, uint32_t value) {
    uint32_t* p = attr_slot(comp, id, reg);
    if (!p) return false;
    return g_memcpy(p, &value, 4);
}

void apply_level(Pending& q, const Comps& c, const Ctx& x) {
    KilnProgressionResult& r = q.res;
    const auto balance = g_balance.values();
    const uint32_t level = balance.clamp_level(q.req.value);
    const uint32_t cap = balance.level_cap;
    uint32_t need = 0;
    if (!g_xp_for_level(level, x.bal, &need)) {
        r.status = KILN_ERR_INTERNAL;
        set_res_reason(r, "the game's experience table faulted");
        return;
    }
    // as AdminSetCharacterLevel: level, granted 0, experience 0; needed as player_level sets it for a level reached
    // by playing (the admin command itself sets the next level's value)
    bool ok = set_attr(c.level, L.attr_level, x.reg, level) && g_recompute_u32(c.level, x.reg);
    ok = ok && set_attr(c.exp, L.attr_pending, x.reg, 0) && set_attr(c.exp, L.attr_xp, x.reg, 0) &&
         g_recompute_u32(c.exp, x.reg);
    ok = ok && set_attr(c.exp, L.attr_need, x.reg, need) && g_recompute_need(c.exp, x.reg);
    if (!ok) {
        r.status = KILN_ERR_INTERNAL;
        set_res_reason(r, "an attribute write failed");
        return;
    }
    r.applied = level;
    if (level != q.req.value) set_res_reason(r, "level %u is out of range: set to %u (cap %u)", q.req.value, level, cap);
}

void apply_experience(Pending& q, const Comps& c, const Ctx& x, KilnProgramCtx* ctx, const uint64_t* iter,
                      KilnEntity e) {
    KilnProgressionResult& r = q.res;
    if (q.req.op == KILN_PROG_OP_SET_EXPERIENCE) {
        if (!set_attr(c.exp, L.attr_xp, x.reg, q.req.value) || !g_recompute_u32(c.exp, x.reg)) {
            r.status = KILN_ERR_INTERNAL;
            set_res_reason(r, "an attribute write failed");
            return;
        }
        r.applied = q.req.value;
        return;
    }
    if (r.before.level_cap && r.before.level >= r.before.level_cap) {
        r.status = KILN_ERR_UNAVAILABLE;
        set_res_reason(r, "level %u is the level cap: the game discards new experience", r.before.level);
        return;
    }
    uint32_t* pend = attr_slot(c.exp, L.attr_pending, x.reg);
    if (!pend) {
        r.status = KILN_ERR_INTERNAL;
        set_res_reason(r, "the granted-experience attribute did not resolve");
        return;
    }
    const uint32_t old = read_u32(pend);
    const uint64_t sum = static_cast<uint64_t>(old) + q.req.value;
    const uint32_t v = sum > 0x7fffffffu ? 0x7fffffffu : static_cast<uint32_t>(sum);
    // as the game's quest/item-set rewards: granted += amount, the formulas re-run, XPGainedEvent
    if (!g_memcpy(pend, &v, 4) || !g_recompute_u32(c.exp, x.reg)) {
        r.status = KILN_ERR_INTERNAL;
        set_res_reason(r, "an attribute write failed");
        return;
    }
    r.applied = v - old;
    if (!(q.req.flags & KILN_PROG_NO_EVENT) && g_events_ok && s_ev >= 0 && iter[s_ev]) {
        if (auto* ev = static_cast<uint8_t*>(g_emit(reinterpret_cast<void*>(iter[s_ev]), L.ev_xp, L.ev_xp_size))) {
            const int64_t t = g_time(ctx);
            std::memcpy(ev, &t, 8);
            std::memcpy(ev + 8, &e, 4);
            std::memcpy(ev + 0xc, &r.applied, 4);
            ev[0x10] = static_cast<uint8_t>(q.req.source);
        }
    }
}

// The slot of a node in UnlockedSkillNodes, or -1.
int find_known(const uint8_t* u, uint32_t id) {
    for (int i = 0; i < static_cast<int>(kU_Count); ++i) {
        uint32_t v;
        std::memcpy(&v, u + kU_Known + i * 4, 4);
        if (v == id) return i;
    }
    return -1;
}

// A forced unlock skips the game's rules, and the game checks them again at the character's next join: it resets the whole
// tree then, unless kiln.skills' login guard repairs it first (kiln#236: it takes out what no root reaches, by the game's own
// rules). So force says so instead of leaving a surprise for later (seen: a forced tree that skipped a link).
void warn_forced(KilnProgressionResult& r, const uint8_t* u, const Ctx& x, KilnEntity e) {
    alignas(8) uint8_t ui[kUiSize] = {};
    if (g_ui_rebuild(ui, u, x.tree) != 1) return;
    if (g_connected(ui, x.tree) != 1) {
        set_res_reason(r, "forced: this tree is not linked to a root, so at this character's next join Kiln's login guard takes out "
                          "what no root reaches (without it the game resets the whole tree)");
        return;
    }
    const int64_t spent = g_points_spent(ui, x.tree);
    const int64_t total = x.know ? g_points_total(x.know, x.bal, r.before.level, e) : -1;
    if (spent >= 0 && total >= 0 && spent > total)
        set_res_reason(r, "forced: it costs %lld of %lld points, so the game or Kiln resets it at this character's next join",
                       static_cast<long long>(spent), static_cast<long long>(total));
}

void apply_skill(Pending& q, const Comps& c, const Ctx& x, KilnEntity e, KilnProgramCtx* ctx, const uint64_t* iter) {
    KilnProgressionResult& r = q.res;
    auto* u = static_cast<uint8_t*>(c.unlocked);
    uint8_t init = 0;
    if (!g_memcpy(&init, u, 1) || !init) {
        r.status = KILN_ERR_UNAVAILABLE;
        set_res_reason(r, "the game has not set up this player's skill tree yet");
        return;
    }
    alignas(8) uint8_t ui[kUiSize] = {};
    const bool force = q.req.flags & KILN_PROG_FORCE;
    const KilnSkillsApi* shadow = shadow_api();
    ShadowScope scope(e);
    if (q.req.op == KILN_PROG_OP_RESPEC) {
        // the game's own reset (player_skilltree at login when the tree costs too much), free
        mark(ctx, iter, s_unlocked);
        uint32_t n = 0;
        for (size_t i = 0; i < kU_Count; ++i) {
            uint32_t id;
            std::memcpy(&id, u + kU_Known + i * 4, 4);
            uint8_t& lvl = u[kU_Levels + i];
            if (id == 0) {
                lvl = 0;
                continue;
            }
            const uint8_t* node = g_node(id, x.tree);
            uint8_t max = 0;
            if (node) g_memcpy(&max, node + kN_MaxLevel, 1);
            if (!node || max == 0) {
                std::memset(u + kU_Known + i * 4, 0, 4);
                lvl = 0;
                ++n;
            } else if (lvl >> 5) {
                lvl = static_cast<uint8_t>(lvl & 0x1f);
                ++n;
            }
        }
        ++u[kU_Change];
        uint32_t shadow_levels = 0;
        if (shadow) shadow->shadow_reset(KILN_WORLD_SERVER, e, &shadow_levels);  // their points come back too
        r.applied = n + shadow_levels;
        return;
    }
    const uint32_t id = q.req.node;
    const uint8_t* node = g_node(id, x.tree);
    if (!node) {
        r.status = KILN_ERR_NOT_FOUND;
        set_res_reason(r, "no skill node 0x%08x in the skill tree", id);
        return;
    }
    uint16_t cost = 0;
    uint8_t type = 0, max = 0;
    g_memcpy(&cost, node + kN_Cost, 2);
    g_memcpy(&type, node + kN_Type, 1);
    g_memcpy(&max, node + kN_MaxLevel, 1);
    if (type == 0) {
        r.status = KILN_ERR_INVALID_ARGUMENT;
        set_res_reason(r, "0x%08x is a root node: always unlocked", id);
        return;
    }
    // a shadow node's level is in kiln.skills' table, never in UnlockedSkillNodes
    uint32_t shadow_level = 0;
    const bool is_shadow = shadow && shadow->shadow_level(KILN_WORLD_SERVER, e, id, &shadow_level, nullptr) == KILN_OK;
    const int slot = is_shadow ? -1 : find_known(u, id);
    const uint8_t level = is_shadow ? static_cast<uint8_t>(shadow_level)
                          : slot >= 0 ? static_cast<uint8_t>(u[kU_Levels + slot] >> 5) : 0;
    const bool taken = is_shadow ? shadow_level > 0 : slot >= 0;
    if (q.req.op == KILN_PROG_OP_UNLOCK) {
        if (taken && (max == 0 || level >= max)) {
            r.status = KILN_ERR_INVALID_ARGUMENT;
            set_res_reason(r, max ? "already at its last level (%u)" : "already unlocked", static_cast<unsigned>(max));
            return;
        }
        if (!force) {
            if (g_ui_rebuild(ui, u, x.tree) != 1) {
                r.status = KILN_ERR_INTERNAL;
                set_res_reason(r, "the game's tree rebuild failed");
                return;
            }
            const int reach = g_reachable(id, ui, x.tree);
            if (reach != 1) {
                r.status = KILN_ERR_INVALID_ARGUMENT;
                set_res_reason(r, "not linked to an unlocked node (force skips this)");
                return;
            }
            // the game's own unlock (S 0xbbc60): the price under the player's rules (noted for the NodeSet below, which
            // records it), no cost check for a node of price 0 or while the world's free-skills flag is on, else
            // spent + price <= points
            const uint32_t price = unlock_price(e, id, cost, x.tree, true);
            if (plan::cost_checked(cost, g_free_skills())) {
                const int64_t spent = g_points_spent(ui, x.tree);
                const int64_t total = x.know ? g_points_total(x.know, x.bal, r.before.level, e) : -1;
                if (spent < 0 || total < 0) {
                    r.status = KILN_ERR_UNAVAILABLE;
                    set_res_reason(r, "the skill points did not read (force skips the cost check)");
                    return;
                }
                if (total < spent + price) {
                    r.status = KILN_ERR_INVALID_ARGUMENT;
                    set_res_reason(r, "needs %u skill point(s), %lld available (give points, raise the level, or force)",
                                   static_cast<unsigned>(price), static_cast<long long>(total - spent));
                    return;
                }
            }
        }
        mark(ctx, iter, s_unlocked);
        {
            ForceUnlockScope forced(force);
            if (g_node_set(id, u, true, x.tree) != 1) {
                char why[192] = {};
                size_t len = 0;
                if (shadow &&
                    shadow->header.size >= offsetof(KilnSkillsApi, last_unlock_refusal) + sizeof shadow->last_unlock_refusal &&
                    shadow->last_unlock_refusal && shadow->last_unlock_refusal(why, sizeof why, &len) == KILN_OK && len > 0) {
                    r.status = KILN_ERR_INVALID_ARGUMENT;
                    set_res_reason(r, "%s", why);
                } else {
                    r.status = KILN_ERR_INTERNAL;
                    set_res_reason(r, "the game's unlock refused it (the node list is full?)");
                }
                return;
            }
        }
        if (!is_shadow) ++u[kU_Change];
        r.applied = 1;
        if (force) warn_forced(r, u, x, e);
        return;
    }
    // lock
    if (!taken || (max != 0 && level == 0)) {
        r.status = KILN_ERR_INVALID_ARGUMENT;
        set_res_reason(r, "not unlocked");
        return;
    }
    if (!force && shadow && g_ui_rebuild(ui, u, x.tree) == 1) {
        // a shadow node that would hang in the air: the game's connectivity check only follows native lists
        int32_t linked = 1;
        const bool last_level = is_shadow && level <= 1;
        if (is_shadow && last_level) shadow->shadow_linked(KILN_WORLD_SERVER, e, ui, x.tree, id, &linked);
        if (!linked) {
            r.status = KILN_ERR_INVALID_ARGUMENT;
            set_res_reason(r, "other unlocked nodes depend on it (lock them first, respec, or force)");
            return;
        }
    }
    mark(ctx, iter, s_unlocked);
    if (is_shadow && force && level <= 1) {
        // force also takes a node others hang on: the table is rewritten without it (NodeSet would refuse)
        KilnSkillsShadowEntry entries[256];
        uint32_t n = 0;
        shadow->shadow_get(KILN_WORLD_SERVER, e, entries, 256, &n);
        uint32_t w = 0;
        for (uint32_t i = 0; i < n && i < 256; ++i)
            if (entries[i].node != id) entries[w++] = entries[i];
        if (shadow->shadow_set(KILN_WORLD_SERVER, e, entries, w) != KILN_OK) {
            r.status = KILN_ERR_INTERNAL;
            set_res_reason(r, "the shadow table refused it");
            return;
        }
        r.applied = 1;
        return;
    }
    if (g_node_set(id, u, false, x.tree) != 1) {
        r.status = KILN_ERR_INTERNAL;
        set_res_reason(r, "the game's unlearn refused it");
        return;
    }
    if (is_shadow) {
        r.applied = 1;
        return;  // native nodes didn't change: nothing for the game to re-derive
    }
    if (!force) {
        // as the game's unlearn: the rest must stay connected, else undo
        int connected = g_ui_rebuild(ui, u, x.tree) == 1 ? g_connected(ui, x.tree) : -1;
        if (connected == 1 && shadow) {
            // the game's check follows native lists only: a shadow node may hang on this one
            int32_t linked = 1;
            shadow->shadow_linked(KILN_WORLD_SERVER, e, ui, x.tree, 0, &linked);
            if (!linked) connected = 0;
        }
        if (connected != 1) {
            ForceUnlockScope forced(true);
            g_node_set(id, u, true, x.tree);
            r.status = KILN_ERR_INVALID_ARGUMENT;
            set_res_reason(r, "other unlocked nodes depend on it (lock them first, respec, or force)");
            return;
        }
    }
    ++u[kU_Change];
    r.applied = 1;
}

void apply_points(Pending& q, const Ctx& x, void* queue, KilnEntity e, std::set<uint32_t>& reserved) {
    KilnProgressionResult& r = q.res;
    const uint8_t* block = know_block(x.know, e);
    if (!block) {
        r.status = KILN_ERR_UNAVAILABLE;
        set_res_reason(r, "this player's knowledge is not loaded");
        return;
    }
    std::vector<uint8_t> amounts;
    std::vector<const KnowEntry*> candidates;
    for (const KnowEntry& k : g_know) {
        if (!k.amount || reserved.count(k.id) || g_know_owned(block, k.id) != 0) continue;
        candidates.push_back(&k);
        amounts.push_back(k.amount);
    }
    const auto plan = knowledge_grant(amounts, q.req.value);
    uint32_t pushed = 0;
    bool rejected = false;
    for (size_t i : plan.entries) {
        const KnowEntry& k = *candidates[i];
        if (!g_know_push(queue, k.id, e)) { rejected = true; break; }
        reserved.insert(k.id);
        q.reward_ids.push_back(k.id);
        pushed += k.amount;
    }
    r.applied = pushed;
    const char* reason = rejected ? "the game did not accept the queued reward" : "no unowned skill-point reward fits the remaining amount";
    if (pushed == 0) {
        r.status = KILN_ERR_UNAVAILABLE;
        set_res_reason(r, "%s", reason);
    } else if (pushed < q.req.value) {
        set_res_reason(r, "only %u of %u: %s", pushed, q.req.value, reason);
    }
}

// ------------------------------------------------------------------------------------------------ live balance --
// live-balance 4b: after an effective change of the level cap or an XP row (the content store's notification, tick thread),
// every loaded character's copied Level maximum (Level_Max, the Level block's slot 1) follows the table's cap, then its XP
// requirement follows the resulting Level (refresh_character, progression_caches.h). It runs in a Before stage on the game's
// player_level (kiln.world wraps): in that program's own slot, before its update of the same step, through its own write
// slots and marks. Kiln's own program runs after player_level (both write Level and Experience; the game registers first),
// so where no stage can run it takes the refresh one step late. docs/kiln/services/content.md, docs/re/progression.md.
uint32_t g_attr_level_max = 0;  // Level_Max: the id items/attr.level_max captures (UnlockPerk reads the same Level block)
RefreshSchedule g_refresh;
const KilnCapsApi* g_caps = nullptr;
KilnHandle g_wrap = 0;  // kept across worlds: kiln.world applies it again by program name
bool g_wrap_given_up = false, g_wrap_active_logged = false, g_parked_logged = false;  // tick thread
std::string g_wrap_reason = "the Before stage on player_level was not asked for yet";  // tick thread
int32_t w_level = -1, w_exp = -1, w_reg = -1, w_bal = -1;  // player_level's WRITE / SYS_READ names (set before the wrap)
std::atomic<bool> g_wrap_ready{false};
std::atomic<uint32_t> g_wrap_broken{0};  // a stage could not use the view (1) or mark (2), or iterate (3)

struct RefreshStats {  // any thread; read and cleared in Pre
    std::atomic<uint32_t> characters{0}, unreachable{0}, max_written{0}, need_written{0}, clamped{0}, wrap{0}, program{0};
    std::atomic<uint32_t> problems[kRefreshProblemCount]{};
    std::atomic<uint64_t> last[kRefreshProblemCount]{};  // entity << 32 | the Level it had
} g_rstats;

// One character's blocks for refresh_character: the game's attribute lookup and recomputes, the getters on its table,
// and `mark` (the pass's own marking of Level / Experience for the save and replication) before each write.
struct GameRefreshOps {
    void* level;
    void* exp;
    void* reg;
    void* bal;
    bool (*mark)(void* ctx, bool level);
    void* ctx;
    bool cap(uint32_t* out) const { return F.level_cap && bal && g_level_cap(bal, out); }
    bool read_max(uint32_t* out) const {
        const uint32_t* p = g_attr_level_max ? attr_slot(level, g_attr_level_max, reg) : nullptr;
        return p && g_memcpy(out, p, 4);
    }
    bool write_max(uint32_t v) const {
        return mark(ctx, true) && set_attr(level, g_attr_level_max, reg, v) && g_recompute_u32(level, reg);
    }
    bool read_level(uint32_t* out) const {
        const uint32_t* p = attr_slot(level, L.attr_level, reg);
        return p && g_memcpy(out, p, 4);
    }
    bool need_for(uint32_t lv, uint32_t* out) const { return F.xp_for_level && bal && g_xp_for_level(lv, bal, out); }
    bool read_need(uint32_t* out) const {
        const uint32_t* p = attr_slot(exp, L.attr_need, reg);
        return p && g_memcpy(out, p, 4);
    }
    bool write_need(uint32_t v) const {
        return mark(ctx, false) && set_attr(exp, L.attr_need, reg, v) && g_recompute_need(exp, reg);
    }
};

void note_refresh(KilnEntity e, const CharacterRefresh& r) {
    g_rstats.characters.fetch_add(1, std::memory_order_relaxed);
    if (r.wrote_max) g_rstats.max_written.fetch_add(1, std::memory_order_relaxed);
    if (r.wrote_need) g_rstats.need_written.fetch_add(1, std::memory_order_relaxed);
    if (r.level_after < r.level_before) g_rstats.clamped.fetch_add(1, std::memory_order_relaxed);
    for (uint32_t i = 0; i < kRefreshProblemCount; ++i)
        if (r.problems & (1u << i)) {
            g_rstats.problems[i].fetch_add(1, std::memory_order_relaxed);
            g_rstats.last[i].store(static_cast<uint64_t>(e) << 32 | r.level_after, std::memory_order_relaxed);
        }
}

// Fallback (no stage on player_level): Kiln's program, its own write slots and marks, after player_level in the step.
struct ProgramMarks {
    KilnProgramCtx* ctx;
    const uint64_t* iter;
};
bool program_mark(void* c, bool level) {
    const auto* m = static_cast<ProgramMarks*>(c);
    const int32_t slot = level ? s_level : s_exp;
    if (slot < 0 || !m->iter[slot] || !m->iter[slot + 5]) return false;  // no tracker: never an unmarked write
    W->mark_written(m->ctx, &m->iter[slot]);
    return true;
}
void refresh_in_program(KilnProgramCtx* ctx, uint64_t* iter, KilnEntity e, uint64_t rev) {
    auto at = [&](int32_t slot) { return slot >= 0 ? reinterpret_cast<void*>(iter[slot]) : nullptr; };
    void *level = at(s_level), *exp = at(s_exp), *reg = at(s_reg), *bal = at(s_bal);
    if (level && exp && reg && bal) {
        ProgramMarks m{ctx, iter};
        GameRefreshOps ops{level, exp, reg, bal, &program_mark, &m};
        note_refresh(e, refresh_character(ops));
    } else {
        g_rstats.unreachable.fetch_add(1, std::memory_order_relaxed);
    }
    g_rstats.program.store(1, std::memory_order_relaxed);
    g_refresh.ran(RefreshPath::Program, rev);
}

void KILN_CALL prog_each(KilnProgramCtx* ctx, uint64_t* iter, KilnEntity e, void*) {
    g_updates.fetch_add(1, std::memory_order_relaxed);
    if (const uint64_t rev = g_refresh.program_pending()) refresh_in_program(ctx, iter, e, rev);
    std::vector<Pending> mine;
    std::set<uint32_t> reserved;
    {
        std::lock_guard lock(g_mu);
        if (g_queue.empty()) return;
        // Queued rewards are not yet visible in the ownership block. Do not grant the same flag twice.
        for (const Pending& q : g_applied)
            if (q.req.entity == e) reserved.insert(q.reward_ids.begin(), q.reward_ids.end());
        for (auto it = g_queue.begin(); it != g_queue.end();) {
            if (it->req.entity == e) {
                mine.push_back(std::move(*it));
                it = g_queue.erase(it);
            } else {
                ++it;
            }
        }
    }
    if (mine.empty()) return;
    Comps c;
    c.exp = s_exp >= 0 ? reinterpret_cast<void*>(iter[s_exp]) : nullptr;
    c.level = s_level >= 0 ? reinterpret_cast<void*>(iter[s_level]) : nullptr;
    c.unlocked = s_unlocked >= 0 ? reinterpret_cast<void*>(iter[s_unlocked]) : nullptr;
    Ctx x{s_reg >= 0 ? reinterpret_cast<void*>(iter[s_reg]) : nullptr,
          s_bal >= 0 ? reinterpret_cast<void*>(iter[s_bal]) : nullptr,
          s_tree >= 0 ? reinterpret_cast<void*>(iter[s_tree]) : nullptr,
          s_know >= 0 ? reinterpret_cast<void*>(iter[s_know]) : nullptr};
    const uint64_t step = g_step.load();
    for (Pending& q : mine) {
        KilnProgressionResult& r = q.res;
        r.before = read(e, c, x, step);
        r.status = KILN_OK;
        switch (q.req.op) {
        case KILN_PROG_OP_SET_LEVEL:
        case KILN_PROG_OP_ADD_EXPERIENCE:
        case KILN_PROG_OP_SET_EXPERIENCE:
            if (!g_level_ok || !(r.before.flags & KILN_PROG_HAS_LEVEL) || !x.reg || !x.bal) {
                r.status = KILN_ERR_UNAVAILABLE;
                set_res_reason(r, "levels do not work on this build or for this entity");
                break;
            }
            mark(ctx, iter, s_exp);
            if (q.req.op == KILN_PROG_OP_SET_LEVEL) mark(ctx, iter, s_level);
            if (q.req.op == KILN_PROG_OP_SET_LEVEL) apply_level(q, c, x);
            else apply_experience(q, c, x, ctx, iter, e);
            break;
        case KILN_PROG_OP_UNLOCK:
        case KILN_PROG_OP_LOCK:
        case KILN_PROG_OP_RESPEC:
            if (!g_skills_ok || !c.unlocked || !x.tree) {
                r.status = KILN_ERR_UNAVAILABLE;
                set_res_reason(r, "the skill tree does not work on this build or for this entity");
                break;
            }
            apply_skill(q, c, x, e, ctx, iter);
            break;
        case KILN_PROG_OP_GIVE_POINTS:
            if (!g_know_ok || s_queue < 0 || !iter[s_queue]) {
                r.status = KILN_ERR_UNAVAILABLE;
                set_res_reason(r, "skill-point knowledge does not work on this build");
                break;
            }
            apply_points(q, x, reinterpret_cast<void*>(iter[s_queue]), e, reserved);
            break;
        default:
            r.status = KILN_ERR_INVALID_ARGUMENT;
            set_res_reason(r, "unknown op %u", q.req.op);
        }
        q.applied_step = step;
    }
    std::lock_guard lock(g_mu);
    for (Pending& q : mine) g_applied.push_back(std::move(q));
}

const KilnStr kWrite[] = {{"Experience", 10}, {"Level", 5}, {"UnlockedSkillNodes", 18}};
const KilnStr kWith[] = {{"PlayerState", 11}};
const KilnStr kSingRead[] = {{"impact::AttributeRegistry", 25}, {"BalancingRegistry", 17},
                             {"g38_skilltree::SkillTree", 24}, {"G38Knowledge", 12}};
const KilnStr kSingWrite[] = {{"KnowledgeTriggerQueue", 21}};
const KilnStr kEventsOut[] = {{"XPGainedEvent", 13}};

void register_program() {
    if (!W || W->header.size < sizeof(KilnWorldApi)) {
        set_reason("kiln.world is unavailable: changes are off");
        PW("kiln.world is unavailable: progression changes are off (reads work)");
        return;
    }
    if (!g_level_ok && !g_skills_ok && !g_know_ok) return;
    KilnProgramDesc d{};
    d.size = sizeof d;
    d.flags = KILN_PROGRAM_HOST_ONLY;
    d.name = kstr("kiln_players_progression");
    d.each = &prog_each;
    d.write = KilnNames{kWrite, 3, 0};
    d.with = KilnNames{kWith, 1, 0};
    d.singletons_read = KilnNames{kSingRead, 4, 0};
    d.singletons_read_optional = 0x0Cu;  // the tree and the knowledge may be missing (levels still work)
    d.singletons_write = KilnNames{kSingWrite, 1, 0};
    d.singletons_write_optional = 0x1u;
    if (g_events_ok) d.events_out = KilnNames{kEventsOut, 1, 0};
    if (W->register_program(g_owner, &d, &g_prog) != KILN_OK) {
        set_reason("kiln.world refused the program: changes are off");
        PW("kiln.world refused kiln_players_progression: changes are off (reads work)");
        return;
    }
    s_exp = W->program_slot(g_prog, KILN_SLOT_WRITE, kWrite[0]);
    s_level = W->program_slot(g_prog, KILN_SLOT_WRITE, kWrite[1]);
    s_unlocked = W->program_slot(g_prog, KILN_SLOT_WRITE, kWrite[2]);
    s_reg = W->program_slot(g_prog, KILN_SLOT_SINGLETON, kSingRead[0]);
    s_bal = W->program_slot(g_prog, KILN_SLOT_SINGLETON, kSingRead[1]);
    s_tree = W->program_slot(g_prog, KILN_SLOT_SINGLETON, kSingRead[2]);
    s_know = W->program_slot(g_prog, KILN_SLOT_SINGLETON, kSingRead[3]);
    s_queue = W->program_slot(g_prog, KILN_SLOT_SINGLETON, kSingWrite[0]);
    if (g_events_ok) s_ev = W->program_slot(g_prog, KILN_SLOT_EVENT_OUT, kEventsOut[0]);
    PI("program kiln_players_progression accepted (write slots %d %d %d, singletons %d %d %d %d %d, XPGainedEvent "
       "slot %d)",
       s_exp, s_level, s_unlocked, s_reg, s_bal, s_tree, s_know, s_queue, s_ev);
    g_program_ok = s_exp >= 0 && s_level >= 0 && s_unlocked >= 0 && s_reg >= 0 && s_bal >= 0;
}

// ---- the game's XP gains (0.2.0-dev.32.13): program kiln_players_xp_gained reads XPGainedEvent (events_in, through
// kiln.world's program_events) and turns each into a KILN_PROG_EVENT_EXPERIENCE event. Only reads.
KilnHandle g_xp_prog = 0;
const KilnStr kXpIn[] = {{"XPGainedEvent", 13}};
// Quest rewards kiln.knowledge saw paid (kf-quest-xp): the reader gives the matching announcement the quest's entry id.
std::mutex g_tags_mu;
kiln::progression::XpTags g_tags;  // g_tags_mu
void KILN_CALL xp_event(const void* data, uint32_t size, void*) {
    const auto* b = static_cast<const uint8_t*>(data);
    if (!b || size < L.xpe_player + 4 || size < L.xpe_amount + 4 || size <= L.xpe_source) return;
    uint32_t player = 0, amount = 0;
    std::memcpy(&player, b + L.xpe_player, 4);
    std::memcpy(&amount, b + L.xpe_amount, 4);
    uint32_t entry = 0;
    {
        std::lock_guard lock(g_tags_mu);
        if (g_tags.size()) entry = g_tags.take(player, amount, b[L.xpe_source], g_step.load());
    }
    push_event(KILN_PROG_EVENT_EXPERIENCE, player, amount, b[L.xpe_source], entry);
}
// kiln.knowledge -> here, inside trigger_quest_rewards (a job thread): paid rewards wait for their announcement, withheld
// ones (nothing is announced) become KILN_PROG_EVENT_EXPERIENCE_WITHHELD events now.
void KILN_CALL quest_reward(KilnEntity player, uint32_t entry, const uint32_t* amounts, const uint8_t* sources,
                            uint32_t count, uint8_t withheld) {
    if (!amounts || !sources || count > KILN_PROGRESSION_QUEST_AMOUNTS) return;
    for (uint32_t i = 0; i < count; ++i) {
        if (withheld) {
            push_event(KILN_PROG_EVENT_EXPERIENCE_WITHHELD, player, amounts[i], sources[i], entry);
        } else {
            std::lock_guard lock(g_tags_mu);
            g_tags.add(player, entry, amounts[i], sources[i], g_step.load());
        }
    }
}
void KILN_CALL xp_each(KilnProgramCtx* ctx, uint64_t*, KilnEntity, void*) {
    if (W) W->program_events(ctx, kXpIn[0], &xp_event, nullptr);
}
void register_xp_program() {
    if (!g_xp_seen_ok || !W || W->header.size < offsetof(KilnWorldApi, program_events) + sizeof(void*) || !W->program_events) {
        if (g_xp_seen_ok) PW("XP gains: kiln.world has no program_events (older core): no experience events");
        return;
    }
    KilnProgramDesc d{};
    d.size = sizeof d;
    d.flags = KILN_PROGRAM_SYSTEM | KILN_PROGRAM_HOST_ONLY;
    d.name = kstr("kiln_players_xp_gained");
    d.each = &xp_each;
    d.events_in = KilnNames{kXpIn, 1, 0};
    if (W->register_program(g_owner, &d, &g_xp_prog) != KILN_OK) {
        g_xp_prog = 0;
        PW("kiln.world refused kiln_players_xp_gained: no experience events");
        return;
    }
    g_xp_prog_ok = true;
    PI("program kiln_players_xp_gained accepted (XPGainedEvent in: player +0x%x, amount +0x%x, source +0x%x)", L.xpe_player,
       L.xpe_amount, L.xpe_source);
}

bool program_active() {
    if (!g_program_ok || !W) return false;
    KilnProgramInfo info{};
    info.size = sizeof info;
    return W->program_info(g_prog, &info) == KILN_OK && info.state == KILN_PROGRAM_ACTIVE;
}

// ------------------------------------------------------------------------------------------------ the table -----
bool on_tick() { return g_api && g_api->on_tick_thread(); }
bool available() { return g_level_ok || g_skills_ok || g_know_ok; }

// ------------------------------------------------------------------------------------------------ the stage -----
// The Before stage on player_level (live balance, see "live balance" above). On the slice's thread: atomics only.
struct WrapMarks {
    KilnGameSlice* slice;
    const uint64_t* iter;
    bool failed;
};
bool wrap_mark(void* c, bool level) {
    auto* m = static_cast<WrapMarks*>(c);
    // the engine's MarkWritten with player_level's own write record and job tracker (once per entity and component)
    if (W->game_slice_mark(m->slice, m->iter, KILN_GAME_LIST_WRITE, level ? w_level : w_exp) == KILN_OK) return true;
    m->failed = true;
    return false;
}
struct StageCtx {
    KilnGameSlice* slice;
    uint32_t broken;
};
uint32_t KILN_CALL refresh_each(uint64_t* iter, uint32_t, KilnEntity e, void* user) {
    auto& c = *static_cast<StageCtx*>(user);
    uint32_t n = 0;
    uint8_t writable = 0;
    void* level = W->game_slice_slot(c.slice, iter, KILN_GAME_LIST_WRITE, w_level, &n, &writable);
    const bool level_ok = level && writable && (!n || n == kLevelSize);
    void* exp = W->game_slice_slot(c.slice, iter, KILN_GAME_LIST_WRITE, w_exp, &n, &writable);
    const bool exp_ok = exp && writable && (!n || n == kExperienceSize);
    void* reg = W->game_slice_slot(c.slice, iter, KILN_GAME_LIST_SYS_READ, w_reg, &n, &writable);
    void* bal = W->game_slice_slot(c.slice, iter, KILN_GAME_LIST_SYS_READ, w_bal, &n, &writable);
    if (!level_ok || !exp_ok || !reg || !bal) {
        c.broken = 1;
        return 1;
    }
    WrapMarks m{c.slice, iter, false};
    GameRefreshOps ops{level, exp, reg, bal, &wrap_mark, &m};
    note_refresh(e, refresh_character(ops));
    if (m.failed) {
        c.broken = 2;
        return 1;
    }
    return 0;
}
void KILN_CALL refresh_stage(KilnGameSlice* slice, void*) {
    const uint64_t rev = g_refresh.wrap_pending();
    if (!rev) return;  // idle: this load is the stage's whole cost
    if (!slice || slice->world_kind != KILN_WORLD_SERVER || !slice->count) return;
    StageCtx c{slice, 0};
    if (W->game_slice_iterate(slice, &refresh_each, &c) != KILN_OK && !c.broken) c.broken = 3;
    g_rstats.wrap.store(1, std::memory_order_relaxed);
    if (c.broken) {
        g_wrap_broken.store(c.broken, std::memory_order_relaxed);
        g_refresh.failed(RefreshPath::Wrap);  // not done: Kiln's program takes the revision at the next Pre
        return;
    }
    g_refresh.ran(RefreshPath::Wrap, rev);
}

bool wraps_api() {
    return W && W->header.size >= offsetof(KilnWorldApi, game_slice_mark) + sizeof(void*) && W->game_program_find &&
           W->game_program_info && W->game_program_list && W->game_program_wrap && W->game_program_unwrap &&
           W->game_wrap_info && W->game_slice_iterate && W->game_slice_slot && W->game_slice_mark;
}
bool name_is(KilnStr s, std::string_view want) {
    const std::string_view v(s.ptr, s.len);
    constexpr std::string_view ecs = "keen::ecs::";
    return v == want || (v.size() == ecs.size() + want.size() && v.substr(0, ecs.size()) == ecs && v.substr(ecs.size()) == want);
}
int32_t list_index(int32_t index, int32_t list, std::string_view name) {
    KilnStr names[64]{};
    const int32_t n = W->game_program_list(KILN_WORLD_SERVER, index, list, names, 64);
    for (int32_t i = 0; i < n && i < 64; ++i)
        if (name_is(names[i], name)) return i;
    return -1;
}
void wrap_give_up(std::string why) {
    g_wrap_given_up = true;
    g_wrap_reason = std::move(why);
    PI("live balance: no Before stage on player_level: %s", g_wrap_reason.c_str());
}
// Tick thread (Pre): asks kiln.world for the stage once the server world's directory is read.
void wrap_install() {
    if (!wraps_api()) return wrap_give_up("kiln.world has no program wraps here");
    if (g_caps && g_caps->find) {
        KilnCapRow row{};
        row.size = sizeof row;
        if (g_caps->find(kstr("systems.wraps"), &row) == KILN_OK && row.state != KILN_CAP_AVAILABLE) {
            // asked again at the next Pre: the row follows native SET and the session
            g_wrap_reason = std::string("capability systems.wraps is ") + (row.state == KILN_CAP_PENDING ? "pending" : "not available") +
                            (row.text.len ? " (" + std::string(row.text.ptr, row.text.len) + ")" : std::string());
            return;
        }
    }
    const int32_t index = W->game_program_find(KILN_WORLD_SERVER, kstr("player_level"));
    if (index < 0) {
        g_wrap_reason = "the server world's program directory is not read yet";
        return;
    }
    KilnGameProgramInfo info{};
    info.size = sizeof info;
    if (W->game_program_info(KILN_WORLD_SERVER, index, &info) != KILN_OK) {
        g_wrap_reason = "player_level's directory entry did not read";
        return;
    }
    if (info.flags & (KILN_GAME_PROGRAM_NO_UPDATE | KILN_GAME_PROGRAM_NO_VIEW))
        return wrap_give_up("player_level has no update or no slot view in the server world");
    w_level = list_index(index, KILN_GAME_LIST_WRITE, "Level");
    w_exp = list_index(index, KILN_GAME_LIST_WRITE, "Experience");
    w_reg = list_index(index, KILN_GAME_LIST_SYS_READ, "impact::AttributeRegistry");
    w_bal = list_index(index, KILN_GAME_LIST_SYS_READ, "BalancingRegistry");
    if (w_level < 0 || w_exp < 0 || w_reg < 0 || w_bal < 0)
        return wrap_give_up("player_level does not write Level and Experience or read the attribute and balancing registries");
    const KilnResult rc =
        W->game_program_wrap(g_owner, KILN_WORLD_SERVER, index, KILN_WRAP_BEFORE, 1000000, &refresh_stage, nullptr, &g_wrap);
    if (rc != KILN_OK || !g_wrap) {
        g_wrap = 0;
        return wrap_give_up(rc == KILN_ERR_UNAVAILABLE ? "kiln.world's wraps are off (native SET is loaded, or wraps do not work here)"
                                                       : "kiln.world refused the Before stage (" + std::to_string(rc) + ")");
    }
    g_wrap_reason = "the Before stage on player_level is not applied yet (kiln.world applies it in the world's next Pre)";
}
// Tick thread (Pre): can the stage run the refresh in this step?
bool wrap_follow() {
    if (!g_wrap && !g_wrap_given_up) wrap_install();
    bool ready = false;
    if (const uint32_t broken = g_wrap_broken.exchange(0); broken && g_wrap) {
        W->game_program_unwrap(g_wrap);
        g_wrap = 0;
        wrap_give_up(broken == 2 ? "the stage could not mark player_level's Level/Experience for the save and replication"
                                 : "the stage could not use player_level's view of Level/Experience");
    } else if (g_wrap) {
        KilnGameWrapInfo info{};
        info.size = sizeof info;
        if (W->game_wrap_info(g_wrap, &info) != KILN_OK) {
            g_wrap = 0;
            wrap_give_up("kiln.world no longer knows the stage");
        } else if (info.state == KILN_WRAP_ACTIVE && info.disabled == KILN_WRAP_OK) {
            ready = true;
            if (!g_wrap_active_logged) {
                g_wrap_active_logged = true;
                PI("live balance: the Before stage on player_level is active: a level cap or XP change refreshes the loaded "
                   "characters' Level maximum and XP requirement before the game's next level-up");
            }
        } else if (info.state == KILN_WRAP_PENDING) {
            g_wrap_reason = "the Before stage on player_level is not applied yet (kiln.world applies it in the world's next Pre)";
        } else {
            // kiln.world catches a stage fault outside our callback. An earlier slice may have recorded success, while
            // this slice (and every slice skipped after a fault or budget disable) still needs the revision's refresh.
            if (info.disabled != KILN_WRAP_OK) g_refresh.failed(RefreshPath::Wrap);
            info.detail[sizeof info.detail - 1] = 0;
            if (info.state == KILN_WRAP_ACTIVE) W->game_program_unwrap(g_wrap);  // disabled after a fault or overruns
            g_wrap = 0;
            wrap_give_up(std::string("kiln.world stopped the stage") + (info.detail[0] ? ": " : "") + info.detail);
        }
    }
    g_wrap_ready.store(ready, std::memory_order_release);
    return ready;
}

void log_refresh_done(uint64_t rev) {
    auto take = [](std::atomic<uint32_t>& a) { return a.exchange(0, std::memory_order_relaxed); };
    const uint32_t n = take(g_rstats.characters), unreachable = take(g_rstats.unreachable), max = take(g_rstats.max_written),
                   need = take(g_rstats.need_written), clamped = take(g_rstats.clamped), wrap = take(g_rstats.wrap),
                   program = take(g_rstats.program);
    // A batch can land after our Pre and run in the program this step, before Pre ever sees a pending fallback.
    if (program && g_refresh.take_fallback_note()) PW("%s", fallback_line(g_wrap_reason).c_str());
    PI("live balance refresh %llu: %u character(s) (%u Level maximum(s) and %u XP requirement(s) written, %u lowered to the "
       "cap by the game's clamp) %s",
       static_cast<unsigned long long>(rev), n, max, need, clamped,
       !program ? "before player_level (its Before stage)"
       : !wrap  ? "after player_level (Kiln's program, one step late)"
                : "partly in the Before stage, then after player_level (Kiln's program took over)");
    if (unreachable) PW("live balance refresh %llu: %u character(s) without Level/Experience slots", static_cast<unsigned long long>(rev), unreachable);
    for (uint32_t i = 0; i < kRefreshProblemCount; ++i)
        if (const uint32_t k = take(g_rstats.problems[i])) {
            const uint64_t last = g_rstats.last[i].load(std::memory_order_relaxed);
            PW("live balance refresh %llu: %u character(s): %s (last: entity %u at level %u)", static_cast<unsigned long long>(rev), k,
               refresh_problem_name(1u << i), static_cast<uint32_t>(last >> 32), static_cast<uint32_t>(last));
        }
}

// Tick thread, Pre (no slice runs): what ran in the last step is done; a pending refresh goes where it can run now.
void live_balance_pre() {
    if (!g_level_ok) return;
    const bool wrap = wrap_follow();
    uint64_t done = 0;
    const RefreshPath path = g_refresh.settle(wrap, program_active(), &done);
    if (done) log_refresh_done(done);
    if (path == RefreshPath::Program && g_refresh.take_fallback_note()) PW("%s", fallback_line(g_wrap_reason).c_str());
    if (path == RefreshPath::None && g_refresh.parked() && !g_parked_logged) {
        g_parked_logged = true;
        PW("live balance: a level cap/XP refresh waits: neither the Before stage on player_level (%s) nor "
           "kiln_players_progression can run",
           g_wrap_reason.c_str());
    }
}

KilnResult KILN_CALL t_status(KilnProgressionStatus* out) {
    if (!out || out->size < sizeof(KilnProgressionStatus)) return KILN_ERR_INVALID_ARGUMENT;
    KilnProgressionStatus s{};
    s.size = sizeof s;
    s.level = g_level_ok;
    s.skills = g_skills_ok;
    s.knowledge = g_know_ok;
    s.events = g_events_ok;
    s.program = program_active();
    s.world = g_world_ok;
    s.xp_gained = g_xp_prog_ok && g_xp_prog && W && [] {
        KilnProgramInfo info{};
        info.size = sizeof info;
        return W->program_info(g_xp_prog, &info) == KILN_OK && (info.state == KILN_PROGRAM_ACTIVE || info.state == KILN_PROGRAM_PENDING);
    }();
    const auto balance = g_balance.values();
    s.level_cap = balance.level_cap;
    s.points_per_level = balance.per_level;
    s.knowledge_plus1 = g_know_plus1;
    s.submitted = g_submitted;
    s.applied = g_applied_n;
    s.failed = g_failed;
    s.program_updates = g_updates;
    s.last_seq = g_seq_pub;
    {
        std::lock_guard lock(g_mu);
        s.tree_nodes = static_cast<uint32_t>(g_tree.size());
        s.knowledge_entries = static_cast<uint32_t>(g_know.size());
        s.pending = static_cast<uint32_t>(g_queue.size() + g_applied.size());
        std::snprintf(s.reason, sizeof s.reason, "%s", g_reason.c_str());
    }
    *out = s;
    return KILN_OK;
}

KilnResult KILN_CALL t_get(KilnEntity e, KilnProgression* out) {
    if (!out || e == 0) return KILN_ERR_INVALID_ARGUMENT;
    if (!available()) return KILN_ERR_UNAVAILABLE;
    if (!playing(e)) return KILN_ERR_NOT_FOUND;
    if (!on_tick()) {
        if (e > 64) return KILN_ERR_NOT_FOUND;
        const uint64_t session = session_of(e);
        std::lock_guard lock(g_mu);
        if (g_snap[e].size == 0 || g_snap_session[e] != session) return KILN_ERR_NOT_FOUND;  // the last character's
        *out = g_snap[e];
        out->flags |= KILN_PROG_SNAPSHOT;
        return KILN_OK;
    }
    setup_world();
    Comps c;
    if (!comps_of(e, &c)) return KILN_ERR_NOT_FOUND;
    const Ctx x{g_w.attr_reg, g_w.balancing, g_w.tree, g_w.knowledge};
    const Reuse reuse{print_world(x), true};
    *out = read(e, c, x, g_step.load(), &reuse);
    return KILN_OK;
}

KilnResult KILN_CALL t_nodes(KilnEntity e, KilnSkillNodeState* out, uint32_t capacity, uint32_t* out_count) {
    if ((!out && capacity) || e == 0) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_skills_ok) return KILN_ERR_UNAVAILABLE;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!playing(e)) return KILN_ERR_NOT_FOUND;
    setup_world();
    Comps c;
    comps_of(e, &c);
    if (!c.unlocked) return KILN_ERR_NOT_FOUND;
    uint8_t u[kUnlockedSize];
    if (!g_memcpy(u, c.unlocked, sizeof u)) return KILN_ERR_INTERNAL;
    uint32_t n = 0;
    for (size_t i = 0; i < kU_Count; ++i) {
        uint32_t id;
        std::memcpy(&id, u + kU_Known + i * 4, 4);
        if (!id) continue;
        const uint8_t* node = g_node(id, g_w.tree);
        uint8_t max = 0, type = 0;
        uint16_t cost = 0;
        if (node) {
            g_memcpy(&max, node + kN_MaxLevel, 1);
            g_memcpy(&type, node + kN_Type, 1);
            g_memcpy(&cost, node + kN_Cost, 2);
        }
        const uint8_t level = max ? static_cast<uint8_t>(u[kU_Levels + i] >> 5) : 1;
        if (max && level == 0) continue;  // a node with levels at level 0 is not unlocked
        if (n < capacity) {
            out[n].id = id;
            out[n].level = level;
            out[n].max_level = max;
            out[n].cost = static_cast<uint16_t>(type == 0 ? 0 : cost * (max ? level : 1));
        }
        ++n;
    }
    // the player's shadow nodes (kiln.skills' table): the same list as far as anyone reading it is concerned
    if (const KilnSkillsApi* shadow = shadow_api()) {
        KilnSkillsShadowEntry entries[256];
        uint32_t m = 0;
        shadow->shadow_get(KILN_WORLD_SERVER, e, entries, 256, &m);
        for (uint32_t i = 0; i < m && i < 256; ++i) {
            const uint8_t* node = g_node(entries[i].node, g_w.tree);
            uint8_t max = 0;
            uint16_t cost = 0;
            if (node) {
                g_memcpy(&max, node + kN_MaxLevel, 1);
                g_memcpy(&cost, node + kN_Cost, 2);
            }
            if (n < capacity) {
                out[n].id = entries[i].node;
                out[n].level = entries[i].level;
                out[n].max_level = max;
                out[n].cost = static_cast<uint16_t>(cost * (max ? entries[i].level : 1));
            }
            ++n;
        }
    }
    if (out_count) *out_count = n;
    return n > capacity ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}

KilnResult KILN_CALL t_tree(KilnSkillNode* out, uint32_t capacity, uint32_t* out_count) {
    if (!out && capacity) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_skills_ok) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lock(g_mu);
    const uint32_t n = static_cast<uint32_t>(g_tree.size());
    for (uint32_t i = 0; i < n && i < capacity; ++i) out[i] = g_tree[i];
    if (out_count) *out_count = n;
    if (n == 0) return KILN_ERR_NOT_FOUND;  // before the world's first step
    return n > capacity ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}

KilnResult submit_impl(KilnOwner owner, const KilnProgressionRequest* rq, uint64_t* out_request, bool gate) {
    if (!rq || rq->size < sizeof(KilnProgressionRequest) || rq->entity == 0) return KILN_ERR_INVALID_ARGUMENT;
    switch (rq->op) {
    case KILN_PROG_OP_SET_LEVEL:
        if (rq->value < 1 || rq->value > 1000) return KILN_ERR_INVALID_ARGUMENT;
        if (!g_level_ok) return KILN_ERR_UNAVAILABLE;
        break;
    case KILN_PROG_OP_ADD_EXPERIENCE:
        if (rq->value < 1 || rq->value > 100000000u || rq->source > 6) return KILN_ERR_INVALID_ARGUMENT;
        if (!g_level_ok) return KILN_ERR_UNAVAILABLE;
        break;
    case KILN_PROG_OP_SET_EXPERIENCE:
        if (rq->value > 100000000u) return KILN_ERR_INVALID_ARGUMENT;
        if (!g_level_ok) return KILN_ERR_UNAVAILABLE;
        break;
    case KILN_PROG_OP_GIVE_POINTS:
        if (rq->value < 1 || rq->value > 1000) return KILN_ERR_INVALID_ARGUMENT;
        if (!g_know_ok) return KILN_ERR_UNAVAILABLE;
        break;
    case KILN_PROG_OP_UNLOCK:
    case KILN_PROG_OP_LOCK:
        if (rq->node == 0) return KILN_ERR_INVALID_ARGUMENT;
        [[fallthrough]];
    case KILN_PROG_OP_RESPEC:
        if (!g_skills_ok) return KILN_ERR_UNAVAILABLE;
        break;
    default: return KILN_ERR_INVALID_ARGUMENT;
    }
    if (rq->flags & ~(KILN_PROG_FORCE | KILN_PROG_NO_EVENT)) return KILN_ERR_INVALID_ARGUMENT;
    if (!program_active()) return KILN_ERR_UNAVAILABLE;
    const uint64_t session = session_of(rq->entity);  // before playing(): a change of character in between is refused later
    if (!playing(rq->entity)) return KILN_ERR_NOT_FOUND;
    std::lock_guard lock(g_mu);
    if (!gate && kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    if (g_queue.size() >= 256) return KILN_ERR_BUFFER_TOO_SMALL;
    Pending p;
    p.id = g_next_id++;
    p.owner = owner;
    p.gate = gate;
    p.req = *rq;
    p.submitted_step = g_step.load();
    p.session = session;
    p.res.size = sizeof p.res;
    p.res.op = rq->op;
    p.res.request = p.id;
    p.res.entity = rq->entity;
    g_queue.push_back(p);
    g_submitted.fetch_add(1);
    if (out_request) *out_request = p.id;
    return KILN_OK;
}

KilnResult KILN_CALL t_submit(KilnOwner owner, const KilnProgressionRequest* rq, uint64_t* out_request) {
    return submit_impl(owner, rq, out_request, false);
}

KilnResult KILN_CALL t_result(uint64_t request, KilnProgressionResult* out) {
    if (!out || request == 0) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mu);
    const KilnProgressionResult& r = g_results[request % g_results.size()];
    if (r.request != request) return KILN_ERR_NOT_FOUND;
    *out = r;
    return KILN_OK;
}

KilnResult KILN_CALL t_events(uint64_t after, KilnProgressionEvent* out, uint32_t capacity, uint32_t* out_count) {
    if (!out && capacity) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mu);
    uint64_t from = after + 1;
    const uint64_t oldest = g_seq >= g_ring.size() ? g_seq - g_ring.size() + 1 : 1;
    if (from < oldest) from = oldest;
    uint32_t n = 0;
    for (uint64_t s = from; s <= g_seq && n < capacity; ++s) out[n++] = g_ring[s % g_ring.size()];
    if (out_count) *out_count = n;
    return KILN_OK;
}

uint64_t KILN_CALL t_last_seq() { return g_seq_pub.load(); }

KilnResult KILN_CALL t_xp_for_level(uint32_t level, uint32_t* out_needed, uint32_t* out_cap) {
    if (!out_needed || level == 0 || level > 1000) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_level_ok) return KILN_ERR_UNAVAILABLE;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    setup_world();
    if (!g_w.balancing) return KILN_ERR_UNAVAILABLE;
    if (!g_xp_for_level(level, g_w.balancing, out_needed)) return KILN_ERR_INTERNAL;
    if (out_cap) *out_cap = g_balance.values().level_cap;
    return KILN_OK;
}

KilnResult KILN_CALL t_simulate(const KilnSkillSimStep* steps, uint32_t count, KilnSkillSimResult* out) {
    if ((!steps || !out) && count) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_skills_ok) return KILN_ERR_UNAVAILABLE;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    setup_world();
    if (!g_w.tree) return KILN_ERR_UNAVAILABLE;
    // A fresh UnlockedSkillNodes: initialised, nothing known (root nodes are implicit: the game's link check counts a
    // root neighbour as unlocked).
    alignas(8) static uint8_t u[kUnlockedSize];
    alignas(8) static uint8_t ui[kUiSize];
    std::memset(u, 0, sizeof u);
    u[0] = 1;
    for (uint32_t i = 0; i < count; ++i) {
        KilnSkillSimResult& r = out[i];
        r = KilnSkillSimResult{};
        r.op = steps[i].op;
        r.node = steps[i].node;
        if (g_ui_rebuild(ui, u, g_w.tree) != 1) return KILN_ERR_INTERNAL;
        r.reachable = g_reachable(steps[i].node, ui, g_w.tree) == 1;
        switch (steps[i].op) {
        case KILN_SIM_UNLOCK: r.ok = g_node_set(steps[i].node, u, true, g_w.tree) == 1; break;
        case KILN_SIM_LOCK: r.ok = g_node_set(steps[i].node, u, false, g_w.tree) == 1; break;
        case KILN_SIM_RESPEC:
            std::memset(u, 0, sizeof u);
            u[0] = 1;
            r.ok = true;
            break;
        case KILN_SIM_CHECK: r.ok = true; break;
        default: return KILN_ERR_INVALID_ARGUMENT;
        }
        if (g_ui_rebuild(ui, u, g_w.tree) != 1) return KILN_ERR_INTERNAL;
        r.connected = g_connected(ui, g_w.tree) == 1;
        const int64_t spent = g_points_spent(ui, g_w.tree);
        r.spent = spent > 0 ? static_cast<uint32_t>(spent) : 0;
        for (int k = 0; k < 4; ++k) {
            uint64_t m;
            std::memcpy(&m, ui + k * 8, 8);
            r.nodes += static_cast<uint32_t>(__builtin_popcountll(m));
        }
        const int slot = find_known(u, steps[i].node);
        r.level = slot >= 0 ? static_cast<uint8_t>(u[kU_Levels + slot] >> 5) : 0;
    }
    return KILN_OK;
}

// respec-apis (0.2.0-dev.32.11): the restore plan (progression_plan.h) with the game's own functions on a COPY of the player's
// UnlockedSkillNodes, as t_simulate does on an empty one. No ShadowScope around the link check and the setter: on a scratch
// list kiln.skills' hooks then note no skill-cost discount, write no record and refuse a shadow node (which the plan never
// passes). The starting points are the scoped read every progression read makes (what apply_skill's check compares); each
// step's price is the one apply_skill charges (unlock_price without a note) and the free-skills flag the one it reads.
struct PlanOps {
    void* tree;
    uint8_t* list;       // the copy
    uint8_t* ui;         // its masks, rebuilt by rebuild()
    const KilnSkillsApi* shadow;
    KilnEntity e;
    plan::NodeFacts facts(uint32_t id) const {
        plan::NodeFacts f;
        const uint8_t* node = g_node(id, tree);
        if (!node) return f;
        uint8_t type = 0;
        f.known = g_memcpy(&type, node + kN_Type, 1) && g_memcpy(&f.max, node + kN_MaxLevel, 1) && g_memcpy(&f.cost, node + kN_Cost, 2);
        f.root = f.known && type == 0;
        uint32_t level = 0;
        f.shadow = f.known && shadow && shadow->shadow_level(KILN_WORLD_SERVER, e, id, &level, nullptr) == KILN_OK;
        if (f.known) {
            const uint32_t paid = unlock_price(e, id, f.cost, tree, false);
            f.paid = static_cast<uint16_t>(paid < f.cost ? paid : f.cost);
        }
        return f;
    }
    int free_skills() const { return g_free_skills(); }
    int rebuild() { return g_ui_rebuild(ui, list, tree); }
    int reachable(uint32_t id) { return g_reachable(id, ui, tree); }
    int unlock(uint32_t id) { return g_node_set(id, list, true, tree); }
    int connected() { return g_connected(ui, tree); }
};

KilnResult KILN_CALL t_plan(KilnEntity e, const KilnSkillPlanEntry* build, uint32_t count, KilnSkillPlanResult* out,
                            uint32_t* order, uint32_t order_capacity) {
    if (!out || out->size < sizeof(KilnSkillPlanResult) || (!build && count) || count > KILN_PLAN_MAX_BUILD ||
        (!order && order_capacity) || e == 0)
        return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t size = out->size;
    // since 0.2.0-dev.33.2: the caller's flags (that field was reserved and zero); out->flags says which this plan honoured
    const bool assume_reset = (out->flags & KILN_PLAN_F_ASSUME_RESET) != 0;
    std::memset(out, 0, sizeof(KilnSkillPlanResult));
    out->size = size;
    out->flags = assume_reset ? KILN_PLAN_F_ASSUME_RESET : 0;
    if (!g_skills_ok) return KILN_ERR_UNAVAILABLE;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    setup_world();
    if (!g_w.tree) return KILN_ERR_UNAVAILABLE;
    Comps c;
    if (!playing(e) || !comps_of(e, &c) || !c.unlocked) {
        out->problem = KILN_PLAN_NOT_A_PLAYER;
        return KILN_OK;
    }
    alignas(8) uint8_t list[kUnlockedSize];
    alignas(8) uint8_t ui[kUiSize] = {};
    if (!g_memcpy(list, c.unlocked, sizeof list) || !list[0]) {  // initialized: the game has set this player's tree up
        out->problem = KILN_PLAN_UNAVAILABLE;
        return KILN_OK;
    }
    // ASSUME_RESET: the copy starts as t_simulate's does (initialised, nothing known: roots are implicit), whatever the
    // player has now; the player's own list is never touched either way
    if (assume_reset) {
        std::memset(list, 0, sizeof list);
        list[0] = 1;
    }
    const KilnSkillsApi* shadow = shadow_api();
    std::vector<plan::Want> wants;
    wants.reserve(count);
    for (uint32_t i = 0; i < count; ++i) wants.push_back({build[i].node, build[i].level});
    // what the player has: the list's nodes with a level, then the shadow table's (ASSUME_RESET: nothing, the copy is empty)
    std::vector<plan::Want> current;
    for (size_t i = 0; i < kU_Count && !assume_reset; ++i) {
        uint32_t id;
        std::memcpy(&id, list + kU_Known + i * 4, 4);
        if (!id) continue;
        uint8_t max = 0;
        if (const uint8_t* node = g_node(id, g_w.tree)) g_memcpy(&max, node + kN_MaxLevel, 1);
        const uint32_t level = max ? static_cast<uint32_t>(list[kU_Levels + i] >> 5) : 1;
        if (level) current.push_back({id, level});
    }
    if (shadow && !assume_reset) {
        KilnSkillsShadowEntry entries[256];
        uint32_t n = 0;
        if (shadow->shadow_get(KILN_WORLD_SERVER, e, entries, 256, &n) == KILN_OK)
            for (uint32_t i = 0; i < n && i < 256; ++i)
                if (entries[i].level) current.push_back({entries[i].node, entries[i].level});
    }
    const Ctx x{g_w.attr_reg, g_w.balancing, g_w.tree, g_w.knowledge};
    const Reuse reuse{print_world(x), true};
    const KilnProgression p = read(e, c, x, g_step.load(), &reuse);
    // the spent points: the player's now, or none after a reset (then only the player's total has to read)
    const bool sums = (p.flags & KILN_PROG_HAS_POINTS) && (assume_reset || (p.flags & KILN_PROG_HAS_SKILLS));
    const int64_t start = !sums ? -1 : assume_reset ? int64_t{0} : int64_t{p.points_spent};
    PlanOps ops{g_w.tree, list, ui, shadow, e};
    std::vector<uint32_t> steps;
    const plan::Outcome o = plan::make(wants, current, start, sums ? int64_t{p.points_total} : -1, ops, &steps);
    out->problem = o.problem;
    out->node = o.node, out->level = o.level, out->current = o.current, out->max_level = o.max;
    out->need = o.need, out->have = o.have;
    out->steps = static_cast<uint32_t>(steps.size());
    if (o.problem != plan::kOk) return KILN_OK;
    if (steps.size() > order_capacity) return KILN_ERR_BUFFER_TOO_SMALL;
    if (!steps.empty()) std::memcpy(order, steps.data(), steps.size() * sizeof steps[0]);
    return KILN_OK;
}

// The root id the registry gives an attribute (the value the game puts into a component's rootId at init).
bool attr_root(uint32_t id, void* reg, uint32_t* root) {
    alignas(8) uint8_t out[16] = {};
    if (!gf::items::attrFind::call(g_owner, out, id, reg).ok()) return false;
    __try {
        const uint8_t* info = *reinterpret_cast<uint8_t* const*>(out + 8);
        if (out[0] != 0 || !info) return false;
        *root = *reinterpret_cast<const uint32_t*>(info);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

KilnResult KILN_CALL t_attr_probe(KilnAttrProbe* pr) {
    if (!pr || pr->size < sizeof(KilnAttrProbe) || pr->component > 1) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_level_ok) return KILN_ERR_UNAVAILABLE;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    setup_world();
    if (!g_w.attr_reg) return KILN_ERR_UNAVAILABLE;
    const uint32_t count = pr->component == 0 ? 3u : 2u;
    uint32_t root = 0;
    if (!attr_root(pr->component == 0 ? L.attr_xp : L.attr_level, g_w.attr_reg, &root)) return KILN_ERR_NOT_FOUND;
    alignas(8) uint8_t c[8 + 16] = {};
    std::memcpy(c, &root, 4);
    const uint16_t off = 8;
    std::memcpy(c + 4, &off, 2);
    c[6] = 1;  // initialised
    c[7] = static_cast<uint8_t>(count);
    std::memcpy(c + 8, pr->storage, 4 * count);
    const uint32_t ids[4] = {L.attr_level, L.attr_xp, L.attr_pending, L.attr_need};
    for (int i = 0; i < 4; ++i) {
        uint32_t* s = attr_slot(c, ids[i], g_w.attr_reg);
        pr->slots[i] = s ? static_cast<int32_t>((reinterpret_cast<uint8_t*>(s) - (c + 8)) / 4) : -1;
    }
    pr->root = root;
    if (pr->set_id) {
        if (!set_attr(c, pr->set_id, g_w.attr_reg, pr->set_value)) return KILN_ERR_NOT_FOUND;
        const bool ok = pr->set_id == L.attr_need ? g_recompute_need(c, g_w.attr_reg) : g_recompute_u32(c, g_w.attr_reg);
        if (!ok) return KILN_ERR_INTERNAL;
    }
    std::memcpy(pr->storage, c + 8, 4 * count);
    return KILN_OK;
}

KilnResult KILN_CALL t_lab_player(KilnEntity e) {
    g_lab_player.store(e);
    return KILN_OK;
}

const KilnProgressionApi kTable = {
    {sizeof(KilnProgressionApi), KILN_PROGRESSION_VERSION},
    &t_status, &t_get, &t_nodes, &t_tree, &t_submit, &t_result, &t_events, &t_last_seq, &t_xp_for_level, &t_simulate,
    &t_attr_probe, &t_lab_player, &t_plan,
};

// ------------------------------------------------------------------------------------------------ Pre -----------
bool g_world_logged = false;

void finish(Pending& q) {
    KilnProgressionResult& r = q.res;
    r.steps = static_cast<uint32_t>(g_step.load() - q.submitted_step);
    const bool here = q.same_character();  // else another character's values would be read as this one's
    Comps c;
    if (here && comps_of(r.entity, &c)) {
        const Ctx x{g_w.attr_reg, g_w.balancing, g_w.tree, g_w.knowledge};
        const Reuse reuse{print_world(x), true};
        r.after = read(r.entity, c, x, g_step.load(), &reuse);
    }
    if (r.status == KILN_OK && !r.after.size && !r.reason[0])
        set_res_reason(r, r.op == KILN_PROG_OP_GIVE_POINTS
                              ? "queued for the game, but the player left or the world closed before the points were read"
                              : "changed, but the player left or the world closed before the values after it were read");
    if (r.status == KILN_OK) {
        g_applied_n.fetch_add(1);
        if (r.after.size) observe(r.after, r.request);
    } else {
        g_failed.fetch_add(1);
    }
    {
        std::lock_guard lock(g_mu);
        g_results[r.request % g_results.size()] = r;
    }
    static const char* const kOps[] = {"?", "set_level", "add_experience", "set_experience", "give_points", "unlock",
                                       "lock", "respec"};
    logf(r.status == KILN_OK ? KILN_LOG_INFO : KILN_LOG_WARN,
         "progression: request %llu %s entity %u value %u node 0x%08x: %s (applied %u; level %u -> %u, experience %u "
         "-> %u (+%u granted), points %d -> %d of %u, nodes %u -> %u)%s%s",
         static_cast<unsigned long long>(r.request), kOps[r.op < 8 ? r.op : 0], r.entity, q.req.value, q.req.node,
         r.status == KILN_OK ? "ok" : "refused", r.applied, r.before.level, r.after.level, r.before.experience,
         r.after.experience, r.after.experience_pending, r.before.points_available, r.after.points_available,
         r.after.points_total, r.before.nodes, r.after.nodes, r.reason[0] ? ": " : "", r.reason);
    // an old API's request (a mod's Progression.SetLevel, Unlock, ...): the Gate's playerState is told (lane G8)
    if (!q.gate && here) kiln::gate_players::progression_done(q.owner, q.req, r, q.applied_step);
    // a respec answered after its character left: the Gate's lists of that character learn of it all the same
    else if (!q.gate && q.req.op == KILN_PROG_OP_RESPEC && r.status == KILN_OK)
        kiln::gate_players::respec_left(q.session, q.applied_step);
    if (q.req.callback && (q.gate || !kiln::retire::gone(q.owner))) q.req.callback(&r, q.req.user);
}

}  // namespace

void main(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
    if (!gf::bound()) gf::bind_from(api);
    g_knowledge_hook.reset();
    auto feat = [&](const char* n) { return api->feature(kstr(n)); };
    int64_t v = 0;
    auto c32 = [&](const char* n, uint32_t* out) {
        if (!constant(n, &v)) return false;
        *out = static_cast<uint32_t>(v);
        return true;
    };
    F.attr_find = gf::items::attrFind::is_resolved();
    F.recompute = gf::players::attrRecompute::is_resolved();  // players' own entries, not items.gear's/skills.functions
    F.recompute_need = gf::items::attrChanged::is_resolved();
    F.xp_for_level = gf::players::xpForLevel::is_resolved();
    F.level_cap = gf::players::levelCap::is_resolved();
    F.node_by_id = gf::skills::nodeById::is_resolved();
    F.reachable = gf::skills::reachable::is_resolved();
    F.node_set = gf::skills::nodeSet::is_resolved();
    F.ui_rebuild = gf::players::skillUiRebuild::is_resolved();
    F.connected = gf::players::skillTreeConnected::is_resolved();
    F.points_total = gf::players::skillPointsTotal::is_resolved();
    F.points_spent = gf::skills::pointsSpent::is_resolved();
    F.per_level = gf::players::skillPointsPerLevel::is_resolved();
    F.know_index = gf::players::knowledgeIndex::is_resolved();
    F.know_ctx = gf::players::knowledgePlayerContext::is_resolved();
    F.know_push = gf::players::knowledgeQueuePush::is_resolved();
    F.emit = gf::gameplay::emitEvent::is_resolved();
    F.job_program = gf::gameplay::jobProgramId::is_resolved();
    F.job_buffer = gf::gameplay::jobEventBuffer::is_resolved();
    F.program_time = gf::gameplay::programTime::is_resolved();
    F.free_skills = gf::respec::freeSkills::is_resolved();

    bool level = feat("players.progression") && F.attr_find && F.recompute && F.recompute_need &&
                 F.xp_for_level && F.level_cap &&
                 c32("players/attr.level", &L.attr_level) && c32("players/attr.xp", &L.attr_xp) &&
                 c32("players/attr.pending", &L.attr_pending) && c32("players/attr.need", &L.attr_need);
    bool skills = feat("players.skills") && F.node_by_id && F.reachable && F.node_set && F.ui_rebuild &&
                  F.connected && F.points_total && F.points_spent && F.per_level;
    int64_t k[10] = {};
    const bool know_system = constant("players/know.system", &k[0]);
    bool know_layout = (feat("players.skill_knowledge") || feat("players.knowledge_points_wide")) &&
                F.know_index &&
                constant("players/know.single", &k[1]) &&
                constant("players/know.blocks", &k[2]) && constant("players/know.block_valid", &k[3]) &&
                constant("players/know.data", &k[4]) && constant("players/know.data_resource", &k[5]) &&
                constant("players/know.skill_points", &k[6]) && constant("players/know.block_capacity", &k[7]) &&
                constant("players/know.block_values", &k[8]) && constant("players/know.block_stride", &k[9]);
    if (know_layout) {
        L.know_system = k[0], L.know_single = k[1], L.know_blocks = k[2], L.know_valid = k[3], L.know_data = k[4];
        L.know_res = k[5], L.know_points = k[6], L.know_cap = k[7], L.know_values = k[8], L.know_stride = k[9];
        know_layout = L.know_stride > 0 && L.know_stride < 0x1000;
    }
    const bool know = know_layout && know_system && feat("players.skill_knowledge") && F.know_ctx && F.know_push;
    bool events = level && feat("players.progression_events") && F.emit && F.job_program && F.job_buffer &&
                  c32("players/event.xp_gained", &L.ev_xp) && c32("players/event.xp_gained_size", &L.ev_xp_size);
    // the game's XP gains (0.2.0-dev.32.13): XPGainedEvent's fields, read by program kiln_players_xp_gained
    g_xp_seen_ok = feat("players.xp_gained") && c32("players/xp_event.player", &L.xpe_player) &&
                   c32("players/xp_event.amount", &L.xpe_amount) && c32("players/xp_event.source", &L.xpe_source) &&
                   L.xpe_player < 0x100 && L.xpe_amount < 0x100 && L.xpe_source < 0x100;
    // unlock-pricing: the world's free-skills flag, read with the game's own function (the respec's sigdb row; optional:
    // without it Kiln's unlock and plan keep the cost check, as the game does with the flag off on every shipped build)
    if (skills && !F.free_skills)
        PI("skills: the game's free-skills flag is not read on this build (respec/FreeSkills did not resolve): Kiln's unlock "
           "keeps its cost check");
    // live-balance 4b: Level_Max, the copied maximum in the same Level block (the id items/attr.level_max captures from
    // UnlockPerk's own AttrFind; the character load path writes the same id, docs/re/progression.md). Without it only the
    // XP requirement follows a live balance change.
    if (level && constant("items/attr.level_max", &v) && v > 0 && v <= 0xffffffffll && static_cast<uint32_t>(v) != L.attr_level &&
        static_cast<uint32_t>(v) != L.attr_need)
        g_attr_level_max = static_cast<uint32_t>(v);
    if (!level) set_reason("feature players.progression is off on this build");
    if (!skills) set_reason("feature players.skills is off on this build");
    if (!know) set_reason("feature players.skill_knowledge is off on this build");
    // Knowledge points and the cost check need the level; the knowledge part needs the skills for its sums.
    g_level_ok = level;
    g_skills_ok = skills && level;
    g_know_ok = know && skills && level;
    g_events_ok = events;
    PI("layout: level/experience %s, skill tree %s, skill-point knowledge %s, XPGainedEvent %s, Level maximum %s", g_level_ok ? "resolved" : "OFF",
       g_skills_ok ? "resolved" : "OFF", g_know_ok ? "resolved" : "OFF", g_events_ok ? "resolved" : "off",
       g_attr_level_max ? "resolved" : "off (a live level cap change does not refresh the characters' copied maximum)");
    // Every module main returns before content's ready callback registers for resource publication. Some clients'
    // asset service replays already-live resources synchronously there, before players' own ready callback.
    if (g_api->feature(kstr("players.knowledge_points_wide")) && F.know_index && L.know_stride > 0 &&
        constant("players/know.reward_amount", &g_reward_amount) &&
        constant("players/know.reward_stride", &g_reward_stride) && g_reward_amount >= 0 &&
        g_reward_stride > g_reward_amount && gf::players::knowledgePoints::is_resolved()) {
        g_knowledge_hook.assign(
            gf::bound(),
            gf::players::knowledgePoints::override_fn(
                g_owner,
                [](gf::players::knowledgePoints::OverrideEvent& ev) {
                    void* res = hk_knowledge_points(static_cast<KnowledgePointsResult*>(ev.out),
                                                    static_cast<const uint8_t*>(ev.knowledgeSystem),
                                                    static_cast<const uint32_t*>(ev.entityPtr));
                    ev.set_result(res);
                },
                0, 0, "players/KnowledgePoints"));
    }
    if (g_knowledge_hook) PI("knowledge skill points: 32-bit sum enabled");
    else PW("knowledge skill points: 32-bit sum unavailable (players.knowledge_points_wide)");
    static const KilnProgressionInternalApi internal = {
        {sizeof(KilnProgressionInternalApi), KILN_PROGRESSION_INTERNAL_VERSION}, &progression_balance_changed,
        +[]() -> uint8_t { return g_knowledge_hook ? 1u : 0u; }, &quest_reward};
    api->register_service(owner, kstr(KILN_PROGRESSION_INTERNAL_SERVICE), &internal);
    if (!available()) {
        PW("nothing of kiln.progression works on this build: public service not published");
        return;
    }
    api->register_service(owner, kstr(KILN_PROGRESSION_SERVICE), &kTable);
}

void progression_balance_changed() {
    if (!on_tick()) return;  // kiln.progression's caches belong to the server world
    const uintptr_t world = g_api->server_world();
    if (!world) return;
    // Only the resident balance getters: do not force the world's full tree/knowledge setup from inside a content flush.
    void* balancing = reinterpret_cast<void*>(g_api->singleton(world, kstr("BalancingRegistry")));
    if (balancing) {
        auto next = g_balance.values();
        // These getters dereference the BalancingRegistry's resident table, exactly as setup_world does.
        if ((F.level_cap && !g_level_cap(balancing, &next.level_cap)) ||
            (F.per_level && !g_per_level(balancing, &next.per_level)))
            PW("resident balance refresh failed; the previous cache pair was retained");
        else
            g_balance.refresh(next);
    }
    // live-balance 4b: the loaded characters' copied Level maximum and XP requirement, in the next pass that can run (the
    // Before stage on player_level, else Kiln's program); a newer change before that pass supersedes this one.
    if (!g_level_ok) return;
    const RefreshPath path = g_refresh.arm(g_wrap_ready.load(std::memory_order_acquire), program_active());
    // The stage's readiness is Pre's; a stage that is still to come is settled again in the next Pre before any note.
    if (path == RefreshPath::Program && g_wrap_given_up && g_refresh.take_fallback_note())
        PW("%s", fallback_line(g_wrap_reason).c_str());
}

void ready() {
    if (!available()) return;
    W = static_cast<const KilnWorldApi*>(g_api->service(kstr(KILN_WORLD_SERVICE), 1));
    g_caps = static_cast<const KilnCapsApi*>(g_api->service(kstr(KILN_CAPS_SERVICE), KILN_CAPS_VERSION));
    register_program();
    register_xp_program();
}

KilnResult get(KilnEntity e, KilnProgression* out) { return t_get(e, out); }
KilnResult nodes(KilnEntity e, KilnSkillNodeState* out, uint32_t capacity, uint32_t* out_count) {
    return t_nodes(e, out, capacity, out_count);
}
KilnResult submit_gate(KilnOwner owner, const KilnProgressionRequest& rq, uint64_t* out_request) {
    return submit_impl(owner, &rq, out_request, true);
}

void pre(uint64_t step) {
    if (!available()) return;
    g_step.store(step);
    if (!g_api->server_world()) return;
    setup_world();
    // Other loaders may patch the resident balancing table without Kiln's content notification. Keep the readout's
    // per-level input in step with the getter SkillPointsTotal uses, rather than retaining the world's initial value.
    if (g_w.balancing && F.per_level) {
        auto balance = g_balance.values();
        if (g_per_level(g_w.balancing, &balance.per_level)) g_balance.refresh(balance);
    }
    if (!g_world_logged && g_w.looked) {
        g_world_logged = true;
        if (g_program_ok)
            PI("program kiln_players_progression is %s", program_active() ? "active" : "NOT active (changes are off)");
    }
    live_balance_pre();
    // Complete the requests the program applied two steps ago (the game's player_level / player_skilltree ran since).
    std::vector<Pending> done;
    {
        std::lock_guard lock(g_mu);
        for (auto it = g_applied.begin(); it != g_applied.end();) {
            if (it->applied_step + 2 <= step) {
                done.push_back(std::move(*it));
                it = g_applied.erase(it);
            } else {
                ++it;
            }
        }
        // Requests the program never reached: the player left (another one can be on the entity already), or the program does
        // not run.
        for (auto it = g_queue.begin(); it != g_queue.end();) {
            const bool gone = !it->same_character();
            if (gone || step > it->submitted_step + 250) {
                Pending p = std::move(*it);
                it = g_queue.erase(it);
                p.res.status = gone ? KILN_ERR_NOT_FOUND : KILN_ERR_UNAVAILABLE;
                set_res_reason(p.res, gone ? "the player left before the change" : "the program did not reach the player");
                p.applied_step = step;
                done.push_back(std::move(p));
            } else {
                ++it;
            }
        }
    }
    for (Pending& q : done) finish(q);
    // Snapshot + events every 8 steps, or the next sample after a changed balance pair.
    if (!W || !g_balance.sample_due(step)) return;
    const Ctx x{g_w.attr_reg, g_w.balancing, g_w.tree, g_w.knowledge};
    Reuse reuse;
    bool printed = false;  // once for all players, and not at all on an empty server
    for (KilnEntity e = 1; e <= 64; ++e) {
        if (!kiln::players::in_game(e)) {
            if (g_seen[e].valid || g_seen[e].skills) {
                g_seen[e] = SlotSeen{};
                std::lock_guard lock(g_mu);
                g_snap[e] = KilnProgression{};
            }
            continue;
        }
        Comps c;
        if (!comps_of(e, &c)) continue;
        if (!std::exchange(printed, true)) reuse.world = print_world(x);
        ++g_asked.samples;
        observe(read(e, c, x, step, &reuse), 0);
    }
}

void session_end() {
    std::vector<Pending> drop;
    {
        std::lock_guard lock(g_mu);
        // applied already: the program's own answer stays true, only the values after it can no longer be read (after.flags 0)
        for (Pending& p : g_applied) drop.push_back(std::move(p));
        for (Pending& p : g_queue) {
            p.res.status = KILN_ERR_NOT_FOUND;
            set_res_reason(p.res, "the world closed");
            drop.push_back(std::move(p));
        }
        g_queue.clear();
        g_applied.clear();
        for (auto& s : g_snap) s = KilnProgression{};
        g_tree.clear();
    }
    for (auto& s : g_seen) s = SlotSeen{};
    for (Pending& p : drop) finish(p);
    if (g_asked.samples)
        PI("the players were sampled %llu time(s); for that the game was asked for the spent skill points %llu time(s) (%llu on "
           "masks Kiln rebuilt) and for the points in all %llu time(s); %llu read(s) for mods and requests asked it as well",
           static_cast<unsigned long long>(g_asked.samples), static_cast<unsigned long long>(g_asked.spent),
           static_cast<unsigned long long>(g_asked.rebuilt), static_cast<unsigned long long>(g_asked.total),
           static_cast<unsigned long long>(g_asked.requested));
    g_asked = Asked{};
    g_kept = {};
    g_w = World{};
    g_balance.reset();
    g_world_logged = false;
    // the stage stays (kiln.world applies it again in the next server world); a pending refresh belonged to this world
    g_refresh.reset();
    g_wrap_ready.store(false);
    g_wrap_broken.store(0);
    g_wrap_active_logged = g_parked_logged = false;
    for (auto* a : {&g_rstats.characters, &g_rstats.unreachable, &g_rstats.max_written, &g_rstats.need_written, &g_rstats.clamped,
                    &g_rstats.wrap, &g_rstats.program})
        a->store(0);
    for (auto& a : g_rstats.problems) a.store(0);
}

}  // namespace kiln::progression
