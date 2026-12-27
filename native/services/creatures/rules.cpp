// SPDX-License-Identifier: MIT
// gate: binder creatureState (creature rules and attack overrides: behaviour hooks on the game's job threads, D7; since 0.2.0-dev.32.2 PreferTarget writes no target byte itself: its claims go to kiln.world's frame ai.target binder, kiln.internal.world.aitarget, which applies, records and notes them under the calling mod; unproven in a real game)
// kiln.creatures: what runs on the game's job threads for rules and overrides, and the table the tick publishes for it.
//
// The arsenal's constraints and actions are BlobVariants dispatched on a type hash by two functions; an unknown hash
// is false or a no-op. Kiln's kinds carry the hashes of kiln::npc::Constraint and kiln::npc::Action, so without these
// hooks they do nothing, safely.
//
// Threads. ConstraintEval and ActionExec run on job threads inside the sim step, where the tick API faults. So nothing
// here calls anything of the tick API or managed code:
//  - a condition reads the snapshot the tick published before the step (conditions, buffs, phases, overrides);
//  - an action is queued; the tick hands it to its owner in the next Pre (KILN_RULE_WORK_ACTION);
//  - a creature with no row yet asks for one through the same queue, and reads as false until it has it.
// A snapshot is rebuilt in Pre, when no job runs, and swapped with one atomic store; job threads never see a half-built
// one. Three buffers, because a reader of the previous snapshot may in principle still be returning.
//
// Attack overrides need three more hooks (docs/re/npc-internals.md 4.4 has the start paths): SelectAttack and
// AttackAvailable, so that the game's own selection picks the forced attack with all its bookkeeping; the follow-up
// lookup, so that a combo cannot start another attack; and SetCurrentAttack as the one place every attack passes, which
// counts the starts and corrects anything that got past the others.
//
// Hooks go in at first use and come out when nothing uses them, so a server without rule mods runs none of this. kiln.hooks
// never frees a link, so after kMaxRounds installs of a set its links stay in through idle spells and pass through.
#include <windows.h>

#include <intrin.h>

#include <algorithm>
#include <bit>
#include <cstdio>
#include <deque>

#include "game_functions/creatures.g.h"
#include "game_functions/spawn.g.h"
#include "internal.h"
#include "services/kiln_buff_room.h"
#include "services/kiln_time.h"
#include "../world/kiln_world_aitarget_internal.h"  // kiln.internal.world.aitarget: the frame ai.target binder's preferences
#include "../owner_retire.h"

namespace kcr {

namespace {

namespace gf = kiln::gate::functions;

struct RuleSubs {
    gf::Subscription life_destroy;
    gf::Subscription constraint, action;
    gf::Subscription select, available, find, start;
};

// Process-lifetime heap singleton: never calls kiln-core during DLL_PROCESS_DETACH,
// and stays reachable from a static pointer so LSan reports zero leaks in host tests.
RuleSubs& subs() {
    static auto* s = new RuleSubs();
    return *s;
}

constexpr size_t kMaxQueue = 8192;
std::atomic<uint64_t> g_queue_dropped{0};
bool g_queue_drop_warned = false;
constexpr uint32_t kRefreshSteps = 5;  // buffs, phases and the hour are re-read this often
constexpr uint64_t kGoneCheckSteps = 25;
constexpr uint8_t kNoAttack = 0x1f;  // SelectAttack's "nothing available"
constexpr uint32_t kPlaySequenceHash = fnv1a("keen::enemy01::PlayActionSequenceAction");

// Entries that job threads read while other threads add some. An entry never moves and is never freed, so a reader needs no
// lock and no copy of the table. Block k holds 64 << k entries and is made when the first of them is needed, so the blocks
// take at most about twice what is in use (and 64 entries), and no number of Kiln's is the last one.
template <class T>
class Entries {
    static constexpr uint32_t kFirst = 64, kBlocks = 27;  // a block for every uint32 index
    std::atomic<T*> blocks_[kBlocks]{};
    std::atomic<uint32_t> count_{0};
    static uint32_t block_of(uint32_t i) { return static_cast<uint32_t>(std::bit_width(i / kFirst + 1)) - 1; }

public:
    // Any thread. Null: no such entry.
    T* at(uint32_t i) const {
        if (i >= count_.load(std::memory_order_acquire)) return nullptr;
        const uint32_t b = block_of(i);
        return blocks_[b].load(std::memory_order_acquire) + (i - kFirst * ((1u << b) - 1));
    }
    uint32_t count() const { return count_.load(std::memory_order_acquire); }
    // One thread at a time (the caller's lock). The new entry's index.
    uint32_t add() {
        const uint32_t i = count_.load(std::memory_order_relaxed), b = block_of(i);
        if (!blocks_[b].load(std::memory_order_relaxed)) blocks_[b].store(new T[static_cast<size_t>(kFirst) << b], std::memory_order_release);
        count_.store(i + 1, std::memory_order_release);
        return i;
    }
};

struct Row {
    KilnEntity e = 0;
    uint32_t allow = ~0u;
    int16_t forced = -1;
    uint8_t has_override = 0;
    uint32_t phase = 0, game_phase = 0;
    uint32_t nbuffs = 0, nconds = 0;
    const uint32_t* buffs = nullptr;   // in the snapshot's list, as many as it has
    const uint64_t* conds = nullptr;   // the conditions with a value: slot << 1 | value, by slot
};

// Arsenals whose attack selection waits for an override, as many as mods give a picker: sorted, each owner once per arsenal.
struct PickEntry {
    uint64_t lo = 0, hi = 0;
    KilnOwner owner = 0;
    auto operator<=>(const PickEntry&) const = default;
};
std::vector<PickEntry> g_picks;  // tick; job threads read the published snapshot's copy

struct Snapshot {
    std::vector<Row> rows;
    std::vector<PickEntry> picks;
    std::vector<uint32_t> buffs;  // every row's, one after the other
    std::vector<uint64_t> conds;
    uint32_t mask = 0, count = 0;
};
Snapshot g_snap[3];
uint32_t g_next = 0;
std::atomic<const Snapshot*> g_pub{nullptr};
std::atomic<float> g_hour{-1.f};
std::atomic<bool> g_any_override{false};

struct Owned {
    KilnOwner owner;
    int32_t forced;
    uint32_t allow;
};
// One condition a creature asked for or was given: only these take room, whatever number of conditions mods make.
struct Cond {
    uint32_t slot = 0;
    bool asked = false, known = false, value = false;
};
struct Track {
    uint32_t phase = 0, game_phase = 0;
    std::vector<Owned> overrides;  // the newest wins
    std::vector<uint32_t> buffs;
    std::vector<Cond> conds;  // by slot
    bool pick_asked = false;
    std::vector<Cond>::iterator find(uint32_t slot) {
        return std::lower_bound(conds.begin(), conds.end(), slot, [](const Cond& c, uint32_t s) { return c.slot < s; });
    }
    Cond& cond(uint32_t slot) {
        const auto at = find(slot);
        return at != conds.end() && at->slot == slot ? *at : *conds.insert(at, Cond{slot});
    }
};
std::unordered_map<KilnEntity, Track> g_tracks;
bool g_dirty = false;

enum WantKind : uint32_t { W_TRACK, W_CONDITION, W_PICK, W_ACTION, W_PHASE };
struct Want {
    uint32_t kind;
    KilnEntity e;
    uint32_t id;
    KilnEntity target;
    uint64_t life = 0, target_life = 0;
};
std::mutex g_want_mu;
std::vector<Want> g_want;

struct Work {
    KilnRuleWork work;
    uint64_t life, target_life;
};
std::deque<Work> g_work;  // tick only; single-item drains must not move the rest of the queue
std::atomic<uint32_t> g_pump{0};

// Same entry observer and monotonic lifetimes as npcai. Its entity_lifetime API is tick-only, but actions originate
// on jobs (including newly spawned creatures), so capture here under the queue lock instead of calling that API.
std::unordered_map<KilnEntity, uint64_t> g_lives;  // protected by g_want_mu, including the destroy observer
uint64_t g_next_life = 1;  // never reset across worlds
std::atomic<uintptr_t> g_life_storage{0};
bool g_life_warned = false;

uint64_t capture_life(KilnEntity e) {
    if (!e || !g_life_storage.load(std::memory_order_acquire)) return 0;
    auto [it, fresh] = g_lives.try_emplace(e, 0);
    if (fresh) it->second = g_next_life++;
    return it->second;
}

void on_life_destroy(const gf::spawn::destroyEntity::Event& ev) {
    if (ev.cancelled()) return;
    const auto storage = g_life_storage.load(std::memory_order_acquire);
    if (!storage || reinterpret_cast<uintptr_t>(ev.storage) != storage) return;
    std::lock_guard lock(g_want_mu);
    g_lives.erase(ev.entity);
}

std::atomic<bool> g_prefer_world_gone{false};  // a server world stopped (its thread): the next Pre forgets the preferences

void clear_rule_work() {
    g_life_storage.store(0, std::memory_order_release);
    std::lock_guard lock(g_want_mu);
    g_lives.clear();
    g_want.clear();
    g_work.clear();
}

void KILN_CALL on_rules_world(const KilnWorldEvent* ev, void*) {
    if (ev->kind != KILN_WORLD_SERVER || ev->event != KILN_WORLD_STOPPING) return;
    clear_rule_work();
    g_prefer_world_gone.store(true, std::memory_order_release);
}

// How often a condition slot was read, and true. A rule's payload carries the entry's index (rules_condition_index).
struct SlotCount {
    std::atomic<uint64_t> evaluated{0}, truthy{0};
};
Entries<SlotCount> g_slot_counts;
std::mutex g_slot_mu;
std::unordered_map<uint32_t, uint32_t> g_slot_index;  // slot -> its entry; under g_slot_mu

struct Stats {
    std::atomic<uint64_t> constraints{0}, constraints_true{0}, actions{0}, actions_dropped{0}, selects{0}, selects_forced{0},
        selects_filtered{0}, picks_waiting{0}, followups_refused{0}, starts{0}, starts_off{0}, sequences_refused{0},
        pre_ns{0}, pre_calls{0}, job_ticks{0}, job_calls{0};
} S;
std::atomic<uint32_t> g_timing{0};
uint64_t g_tick_hz = 0;

struct Handler {
    std::atomic<KilnRuleJobFn> fn{nullptr};
    std::atomic<void*> user{nullptr};
    KilnOwner owner = 0;  // under g_handler_mu
};
Entries<Handler> g_handlers;  // one per id a rule or a registration named; a rule's payload carries its index (rules_job_index)
// bugs-1206 (owner-retire-p2): a handler is registered on any thread and the owner-retiring observer runs on the revoking
// thread: both, and release_owner, change `owner` under this lock. Job threads only load `fn`, without it.
std::mutex g_handler_mu;
std::unordered_map<uint32_t, uint32_t> g_handler_index;  // handler id -> its entry; under g_handler_mu
// A handler's function and its user, as one pair (review-owner-retire-p2). The observer frees an id on the revoking thread
// while job threads run, and the next owner may take it at once: a function loaded before that must never get the next
// owner's user. Every change stores fn null first, then user (release), then fn; user is loaded (acquire) after fn and fn
// again after it: still the same function, so the user is its own (a later store's user comes after the null).
bool job_handler(uint32_t index, KilnRuleJobFn* fn, void** user) {
    const Handler* h = g_handlers.at(index);
    if (!h) return false;
    *fn = h->fn.load(std::memory_order_acquire);
    if (!*fn) return false;
    *user = h->user.load(std::memory_order_acquire);
    return h->fn.load(std::memory_order_acquire) == *fn;
}

uint32_t live_handlers() {
    uint32_t n = 0;
    for (uint32_t i = 0; i < g_handlers.count(); ++i) n += g_handlers.at(i)->fn.load(std::memory_order_relaxed) != nullptr;
    return n;
}

// Targets being held for a creature: the API's policy (one per creature, its owner, its expiry). The bytes are kiln.world's
// frame ai.target binder's (kiln.internal.world.aitarget): a claim under the stored calling owner, reasserted every Pre,
// released by every way a preference ends (expiry, release, the owner's removal) without touching the selection; a new
// server world ends them all without a call (the binder drops the old world's claims with it).
struct Prefer {
    KilnOwner owner;
    KilnEntity target;
    uint64_t until_ms;
};
std::unordered_map<KilnEntity, Prefer> g_prefer;
uintptr_t g_prefer_world = 0;  // tick: the server world the preferences were made in (g_prefer_world_gone: one stopped)
const KilnWorldAiTargetInternalApi* g_target_api = nullptr;
constexpr char kPreferSource[] = "CreatureRef.PreferTarget";

// target_forget (since 0.2.0-dev.33.2): one binder forget per call, with one claim under the calling mod (hold id from
// g_forget_seq, in kiln.creatures' namespace). The binder forgets only for claims still live when its write runs, so a claim
// stays until the forget ran: the binder reports that in a Pre (on_forgot, which only notes the hold), and the next Pre
// hands the holds back (forget_release writes nothing: forgotten threat is not restored). The owner's removal releases
// the claims still waiting (a forget that has not run yet then forgets nothing); a new server world drops them all
// without a call, as it does the preferences'.
std::unordered_map<uint64_t, KilnOwner> g_forgets;  // hold -> calling owner: submitted, not yet released
std::vector<uint64_t> g_forgets_ran;                // holds whose forget the binder reported (a Pre): released at the next
uint64_t g_forget_seq = 0;
uintptr_t g_forget_world = 0;  // tick: the server world the waiting forgets were made in
constexpr char kForgetSource[] = "CreatureRef.ForgetTarget";

// AI switch: creatures Kiln turned off, with the owners who want it so.
std::unordered_map<KilnEntity, std::vector<KilnOwner>> g_ai_off;

// Layout read from the game's reflection at resolve time.
int64_t g_off_enabled = -1, g_off_behavior_index = -1;
int64_t g_off_phase = -1;
struct BuffList {
    int64_t first = -1;
    uint32_t count = 0;
};
BuffList g_buff_lists[5];
int64_t g_buff_stride = 12, g_buff_cleansed = 4;
constexpr uint32_t kEnemyPhasesDyn = ecs_hash("DynamicEnemyPhases"), kBuffContainer = ecs_hash("BuffContainer"),
                   kAggroDyn = ecs_hash("DynamicAggro");

const KilnTimeApi* g_time = nullptr;
bool g_time_warned = false;
const KilnBuffRoomV1* g_buff_room = nullptr;

const KilnBuffRoomV1* buff_room() {
    if (g_buff_room || !g_api || !g_api->service) return g_buff_room;
    const auto* s = static_cast<const KilnBuffRoomV1*>(
        g_api->service(kstr(KILN_BUFF_ROOM_SERVICE), KILN_BUFF_ROOM_VERSION));
    if (s && s->version == KILN_BUFF_ROOM_VERSION && s->size >= sizeof(KilnBuffRoomV1) && s->rows)
        g_buff_room = s;
    return g_buff_room;
}

// ---- hooks ----

bool g_rule_resolved = false, g_attack_resolved = false;
std::atomic<bool> g_rule_hooks{false}, g_attack_hooks{false};  // the sets in use (their subscriptions answer)
// Each dynamic set is installed and torn down at most kMaxRounds times; after that its subscriptions stay parked through
// idle spells, where the handlers pass through (no Kiln variant in any arsenal, no override, g_attack_hooks false).
constexpr uint32_t kMaxRounds = 64;
uint32_t g_rule_rounds = 0, g_attack_rounds = 0;
int64_t g_ctx_arsenal = -1;
thread_local bool t_bypass_select = false;

inline uint32_t current_target_of(uint8_t* ctx) {
    const auto res = gf::creatures::currentTarget::call(g_owner, ctx);
    return res.ok() ? res.value : 0;
}

uint8_t* call_orig_select(uint8_t* out, uint8_t* ctx, uint64_t style) {
    struct BypassGuard {
        bool prev;
        BypassGuard() noexcept : prev(t_bypass_select) { t_bypass_select = true; }
        ~BypassGuard() noexcept { t_bypass_select = prev; }
        BypassGuard(const BypassGuard&) = delete;
        BypassGuard& operator=(const BypassGuard&) = delete;
    } guard;
    // Downstream of Kiln's override (priority 0), as the old hook's original: a later override never replaces the game's
    // answer Kiln asks for, and higher-priority subscribers see the game's call once.
    const auto res = gf::creatures::selectAttack::call_downstream(g_owner, 0, out, ctx, style);
    return res.ok() ? static_cast<uint8_t*>(res.value) : out;
}

struct Pick {
    bool active = false;
    int32_t forced = -1;
    uint32_t allow = ~0u;
};
thread_local Pick t_pick;

struct PickGuard {
    Pick prev;
    explicit PickGuard(Pick next) noexcept : prev(t_pick) { t_pick = next; }
    ~PickGuard() noexcept { t_pick = prev; }
    PickGuard(const PickGuard&) = delete;
    PickGuard& operator=(const PickGuard&) = delete;
};

inline KilnEntity ctx_entity(uint8_t* ctx) {
    uintptr_t program = 0;
    std::memcpy(&program, ctx + L.ctx_program, 8);
    uint32_t e = 0;
    seh_current_entity(reinterpret_cast<void*>(program), &e);
    return e;
}

inline const Row* row_in(const Snapshot* s, KilnEntity e) {
    if (!s || !s->count || !e) return nullptr;
    uint32_t i = (e * 2654435761u) & s->mask;
    for (;;) {
        const Row& r = s->rows[i];
        if (r.e == e) return &r;
        if (!r.e) return nullptr;
        i = (i + 1) & s->mask;
    }
}

inline const Row* row_of(KilnEntity e) {
    return row_in(g_pub.load(std::memory_order_acquire), e);
}

void want(uint32_t kind, KilnEntity e, uint32_t id = 0, KilnEntity target = 0) {
    std::lock_guard lock(g_want_mu);
    if (g_want.size() >= kMaxQueue) {
        g_queue_dropped.fetch_add(1, std::memory_order_relaxed);
        if (kind == W_ACTION) S.actions_dropped.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    Want w{kind, e, id, target};
    if (kind == W_ACTION) {
        w.life = capture_life(e);
        w.target_life = capture_life(target);
    }
    g_want.push_back(w);
}

inline bool hour_in(float h, float from, float to) {
    if (h < 0) return false;
    return from <= to ? (h >= from && h < to) : (h >= from || h < to);
}

bool eval_kiln(uint8_t* ctx, const RuleCond* c) {
    switch (c->kind) {
        case KILN_RC_CONDITION: {
            const KilnEntity e = ctx_entity(ctx);
            const Row* r = row_of(e);
            SlotCount* counts = g_slot_counts.at(c->index);
            if (counts) counts->evaluated.fetch_add(1, std::memory_order_relaxed);
            const uint64_t* end = r ? r->conds + r->nconds : nullptr;
            const uint64_t* at = r ? std::lower_bound(r->conds, end, static_cast<uint64_t>(c->id) << 1) : nullptr;
            if (at == end || *at >> 1 != c->id) {
                want(W_CONDITION, e, c->id);
                return false;
            }
            const bool v = (*at & 1) != 0;
            if (v && counts) counts->truthy.fetch_add(1, std::memory_order_relaxed);
            return v;
        }
        case KILN_RC_BUFF: {
            const KilnEntity e = ctx_entity(ctx);
            const Snapshot* s = g_pub.load(std::memory_order_acquire);
            const Row* r = row_in(s, e);
            if (!r) {
                want(W_TRACK, e);
                return false;
            }
            for (uint32_t i = 0; i < r->nbuffs; ++i)
                if (r->buffs[i] == c->id) return true;
            return false;
        }
        case KILN_RC_TIME: return hour_in(g_hour.load(std::memory_order_relaxed), c->a, c->b);
        case KILN_RC_PHASE: {
            const KilnEntity e = ctx_entity(ctx);
            const Row* r = row_of(e);
            if (!r) {
                want(W_TRACK, e);
                return c->id == 0;
            }
            return r->phase == c->id || (c->id && r->game_phase == c->id);
        }
        case KILN_RC_JOB: {
            KilnRuleJobFn fn;
            void* user;
            if (!job_handler(c->index, &fn, &user)) return false;
            return fn(ctx_entity(ctx), c->id, c->arg, user) != 0;
        }
        default: return false;
    }
}

void on_constraint(gf::creatures::constraintEval::OverrideEvent& ev) {
    auto* variant = static_cast<uint32_t*>(ev.variant);
    if (!g_rule_hooks.load(std::memory_order_acquire) || *variant != kRuleConstraintHash) {
        ev.call_original();
        return;
    }
    auto* out = static_cast<uint8_t*>(ev.out);
    auto* ctx = static_cast<uint8_t*>(ev.ctx);
    const bool timing = g_timing.load(std::memory_order_relaxed) != 0;
    const uint64_t t0 = timing ? __rdtsc() : 0;
    const int32_t rel = static_cast<int32_t>(variant[1]);
    const auto* c = reinterpret_cast<const RuleCond*>(reinterpret_cast<const uint8_t*>(variant + 1) + rel);
    const bool v = rel != 0 && eval_kiln(ctx, c);
    S.constraints.fetch_add(1, std::memory_order_relaxed);
    if (v) S.constraints_true.fetch_add(1, std::memory_order_relaxed);
    std::memset(out, 0, 8);
    out[8] = v ? 1 : 0;
    if (timing) {
        S.job_ticks.fetch_add(__rdtsc() - t0, std::memory_order_relaxed);
        S.job_calls.fetch_add(1, std::memory_order_relaxed);
    }
    ev.set_result(out);
}

// The record of attack `index`, or null. Needs the record layout: without it AL is all zeros, and the arsenal's own
// GUID would read as the attack list's offset and count (a wild pointer).
inline uint8_t* attack_at(uint8_t* arsenal, uint32_t index) {
    if (!arsenal || !AL.attack_size) return nullptr;
    int32_t rel = 0;
    uint32_t n = 0;
    std::memcpy(&rel, arsenal + AL.attacks, 4);
    std::memcpy(&n, arsenal + AL.attacks + 4, 4);
    if (index >= n || !rel) return nullptr;
    return arsenal + AL.attacks + rel + static_cast<size_t>(index) * AL.attack_size;
}

inline uint8_t* ctx_arsenal(uint8_t* ctx) {
    uint8_t* a = nullptr;
    std::memcpy(&a, ctx + g_ctx_arsenal, 8);
    return a;
}

// Runs the game's selection so that it picks `index`: its bookkeeping (use counters, cooldown group, speed, the chosen
// target) goes to that attack. AttackAvailable refuses the others; the style goes to one the attack has.
uint8_t* force_select(uint8_t* out, uint8_t* ctx, uint64_t style, int32_t index) {
    uint8_t* attack = attack_at(ctx_arsenal(ctx), static_cast<uint32_t>(index));
    if (!attack) return call_orig_select(out, ctx, style);
    uint16_t mask = 0;
    std::memcpy(&mask, attack + AL.attack_style, 2);
    uint64_t st = style & 0xFF;
    if (!((mask >> (st & 15)) & 1) && mask) {
        st = 0;
        while (!((mask >> st) & 1)) ++st;
    }
    uint8_t* res = out;
    {
        PickGuard pick_guard(Pick{true, index, ~0u});
        for (int i = 0; i < 3; ++i) {  // selectionChance can refuse a roll
            res = call_orig_select(out, ctx, st);
            if (!out[0] && out[8] == static_cast<uint8_t>(index)) break;
        }
    }
    if (!out[0] && out[8] == static_cast<uint8_t>(index)) {
        S.selects_forced.fetch_add(1, std::memory_order_relaxed);
        return res;
    }
    // Chance 0 or no style bit at all: the loop never reached it. Answer it directly, if there is someone to hit.
    const uint32_t target = current_target_of(ctx);
    if (!target) return res;
    float threat = 0;
    std::memcpy(&threat, attack + AL.attack_threat, 4);
    std::memset(out, 0, 8);
    const uint32_t idx = static_cast<uint32_t>(index);
    std::memcpy(out + 8, &idx, 4);
    std::memcpy(out + 12, &threat, 4);
    std::memcpy(out + 16, &target, 4);
    S.selects_forced.fetch_add(1, std::memory_order_relaxed);
    return out;
}

void on_select(gf::creatures::selectAttack::OverrideEvent& ev) {
    if (t_bypass_select || !g_attack_hooks.load(std::memory_order_acquire)) {
        ev.call_original();
        return;
    }
    S.selects.fetch_add(1, std::memory_order_relaxed);
    if (!g_any_override.load(std::memory_order_relaxed)) {
        ev.call_original();
        return;
    }
    auto* out = static_cast<uint8_t*>(ev.out);
    auto* ctx = static_cast<uint8_t*>(ev.ctx);
    const KilnEntity e = ctx_entity(ctx);
    const Row* r = row_of(e);
    if (!r || !r->has_override) {
        const Snapshot* s = g_pub.load(std::memory_order_acquire);
        if (uint8_t* arsenal = ctx_arsenal(ctx); arsenal && s && !s->picks.empty()) {
            PickEntry id;  // no owner: before every owner's entry of this arsenal
            std::memcpy(&id.lo, arsenal, 8);
            std::memcpy(&id.hi, arsenal + 8, 8);
            const auto at = std::lower_bound(s->picks.begin(), s->picks.end(), id);
            if (at != s->picks.end() && at->lo == id.lo && at->hi == id.hi) {
                S.picks_waiting.fetch_add(1, std::memory_order_relaxed);
                want(W_PICK, e);
                std::memset(out, 0, 0x14);  // what the game's own "nothing available" writes
                out[0] = kNoAttack;
                ev.set_result(out);
                return;
            }
        }
        ev.call_original();
        return;
    }
    if (r->forced >= 0) {
        ev.set_result(force_select(out, ctx, ev.style, r->forced));
        return;
    }
    if (r->allow == ~0u) {
        ev.call_original();
        return;
    }
    PickGuard pick_guard(Pick{true, -1, r->allow});
    ev.call_original();
}

void on_available(gf::creatures::attackAvailable::OverrideEvent& ev) {
    const Pick p = t_pick;
    if (!g_attack_hooks.load(std::memory_order_acquire) || !p.active) {
        ev.call_original();
        return;
    }
    auto* ctx = static_cast<uint8_t*>(ev.ctx);
    const uint32_t i = static_cast<uint32_t>(ev.index & 0xFF);
    if (p.forced >= 0) {
        if (i != static_cast<uint32_t>(p.forced)) {
            ev.set_result(0);
            return;
        }
        ev.call_original();
        if (ev.result()) return;
        ev.set_result(current_target_of(ctx));  // forced past its range, cooldown and constraints
        return;
    }
    if (i < 32 && !((p.allow >> i) & 1)) {
        S.selects_filtered.fetch_add(1, std::memory_order_relaxed);
        ev.set_result(0);
        return;
    }
    ev.call_original();
}

inline bool refused(const Row* r, uint32_t index) {
    if (!r || !r->has_override) return false;
    if (r->forced >= 0) return index != static_cast<uint32_t>(r->forced);
    return index < 32 && !((r->allow >> index) & 1);
}

// The combo path: inside AttackExecution, a sequence's follow-up that names another attack starts that attack without
// any selection. out = { attack record, index }. One caller.
void on_find(gf::creatures::findAttackBySequence::AfterEvent& ev) {
    if (!g_attack_hooks.load(std::memory_order_acquire) || !g_any_override.load(std::memory_order_relaxed)) return;
    auto* out = static_cast<int64_t*>(ev.out);
    if (!out || !out[0]) return;
    if (refused(row_of(ctx_entity(static_cast<uint8_t*>(ev.ctx))), static_cast<uint32_t>(out[1] & 0xFF))) {
        S.followups_refused.fetch_add(1, std::memory_order_relaxed);
        out[0] = 0;
        out[1] = 0;
    }
}

// SetCurrentAttack(ctx, index): every attack that becomes the creature's selected attack goes through here.
void on_start(gf::creatures::setCurrentAttack::tap_entry::ModifyEvent& ev) {
    if (!g_attack_hooks.load(std::memory_order_acquire)) return;
    if (ev.index == 0xFF) return;
    S.starts.fetch_add(1, std::memory_order_relaxed);
    if (!g_any_override.load(std::memory_order_relaxed)) return;
    const Row* r = row_of(ctx_entity(static_cast<uint8_t*>(ev.ctx)));
    if (!refused(r, ev.index)) return;
    S.starts_off.fetch_add(1, std::memory_order_relaxed);
    if (r->forced >= 0) ev.index = static_cast<uint8_t>(r->forced);
}

// A rule of the game's data may play an attack's sequence directly: with an override on, one it refuses does not start.
bool sequence_refused(uint8_t* ctx, uint32_t* variant) {
    const int32_t rel = static_cast<int32_t>(variant[1]);
    if (!rel) return false;
    const auto* guid = reinterpret_cast<const uint8_t*>(variant + 1) + rel;
    const Row* r = row_of(ctx_entity(ctx));
    if (!r || !r->has_override) return false;
    uint8_t* arsenal = ctx_arsenal(ctx);
    for (uint32_t i = 0; i < 64; ++i) {
        const uint8_t* a = attack_at(arsenal, i);
        if (!a) return false;
        if (std::memcmp(a + AL.attack_sequence, guid, 16) == 0) return refused(r, i);
    }
    return false;
}

void run_attack(uint8_t* ctx, const uint8_t guid[16]) {
    uint8_t* arsenal = ctx_arsenal(ctx);
    int32_t index = -1;
    for (uint32_t i = 0; i < 255; ++i) {
        const uint8_t* a = attack_at(arsenal, i);
        if (!a) break;
        if (std::memcmp(a, guid, 16) == 0) {
            index = static_cast<int32_t>(i);
            break;
        }
    }
    if (index < 0 || !g_attack_hooks.load(std::memory_order_acquire))
        return;  // attack hooks absent or idle (g_attack_hooks requires selectAttack + beginAttack resolved)
    uint8_t out[32] = {};
    force_select(out, ctx, 0, index);
    if (out[0]) return;
    // as the game's SelectAttackAction: the selection's index and target go on to BeginAttack
    uint64_t sel[2] = {};
    std::memcpy(sel, out + 8, 12);
    (void)gf::creatures::beginAttack::call(g_owner, ctx, sel, 0u, 1ull);
}

void on_action(gf::creatures::actionExec::OverrideEvent& ev) {
    if (!g_rule_hooks.load(std::memory_order_acquire)) {
        ev.call_original();
        return;
    }
    auto* ctx = static_cast<uint8_t*>(ev.ctx);
    auto* variant = static_cast<uint32_t*>(ev.variant);
    const uint32_t h = *variant;
    if (h != kRuleActionHash) {
        if (h == kPlaySequenceHash && g_any_override.load(std::memory_order_relaxed) &&
            g_attack_hooks.load(std::memory_order_acquire) && sequence_refused(ctx, variant)) {
            S.sequences_refused.fetch_add(1, std::memory_order_relaxed);
            ev.set_result(0);
            return;
        }
        ev.call_original();
        return;
    }
    const bool timing = g_timing.load(std::memory_order_relaxed) != 0;
    const uint64_t t0 = timing ? __rdtsc() : 0;
    S.actions.fetch_add(1, std::memory_order_relaxed);
    const int32_t rel = static_cast<int32_t>(variant[1]);
    if (rel) {
        const auto* a = reinterpret_cast<const RuleAct*>(reinterpret_cast<const uint8_t*>(variant + 1) + rel);
        switch (a->kind) {
            case KILN_RA_QUEUE:
                want(W_ACTION, ctx_entity(ctx), a->id, current_target_of(ctx));
                break;
            case KILN_RA_PHASE: want(W_PHASE, ctx_entity(ctx), a->id); break;
            case KILN_RA_ATTACK: run_attack(ctx, a->guid); break;
            case KILN_RA_JOB: {
                KilnRuleJobFn fn;
                void* user;
                if (job_handler(a->index, &fn, &user)) fn(ctx_entity(ctx), a->id, a->arg, user);
                break;
            }
            default: break;
        }
    }
    if (timing) {
        S.job_ticks.fetch_add(__rdtsc() - t0, std::memory_order_relaxed);
        S.job_calls.fetch_add(1, std::memory_order_relaxed);
    }
    ev.set_result(0);
}

void refresh_override_flag() {
    bool any = !g_picks.empty();
    if (!any)
        for (const auto& [e, t] : g_tracks)
            if (!t.overrides.empty()) {
                any = true;
                break;
            }
    g_any_override.store(any, std::memory_order_relaxed);
}

// ---- tick side: reading what the table needs ----

uint32_t read_buffs(KilnEntity e, std::vector<uint32_t>* out) {
    out->clear();
    uint32_t n = 0;
    auto* c = static_cast<uint8_t*>(component(e, kBuffContainer, &n));
    if (!c) return 0;
    for (const BuffList& l : g_buff_lists) {
        if (l.first < 0) continue;
        for (uint32_t i = 0; i < l.count; ++i) {
            const int64_t off = l.first + static_cast<int64_t>(i) * g_buff_stride;
            if (static_cast<uint32_t>(off) + 8 > n) break;
            uint32_t id = 0;
            uint8_t cleansed = 0;
            std::memcpy(&id, c + off, 4);
            std::memcpy(&cleansed, c + off + g_buff_cleansed, 1);
            if (id && !cleansed) out->push_back(id);
        }
    }
    if (const KilnBuffRoomV1* br = buff_room()) {
        KilnBuffRoomRow bank[KILN_BUFF_ROOM_BANK]{};
        uint32_t bn = 0;
        if (br->rows(e, bank, KILN_BUFF_ROOM_BANK, &bn) == KILN_OK && bn > 0) {
            const uint32_t take = bn < KILN_BUFF_ROOM_BANK ? bn : KILN_BUFF_ROOM_BANK;
            for (uint32_t i = 0; i < take; ++i)
                if (bank[i].type && !(bank[i].state & 0xFFu)) out->push_back(bank[i].type);
        }
    }
    return static_cast<uint32_t>(out->size());
}

void refresh_tables() {
    const RuleUses u = arsenal_uses();
    if (u.time) {
        if (!g_time && !g_time_warned) {
            g_time = static_cast<const KilnTimeApi*>(g_api->service(kstr(KILN_TIME_SERVICE), 1));
            if (!g_time) {
                g_time_warned = true;
                KC_W("rules: kiln.time is not available: time-of-day conditions stay false");
            }
        }
        if (g_time) {
            KilnTimeState st{};
            st.size = sizeof st;
            if (g_time->get(&st) == KILN_OK) g_hour.store(static_cast<float>(st.hours), std::memory_order_relaxed);
        }
    }
    if (!u.buffs && !u.phase) return;
    std::vector<uint32_t> buffs;
    for (auto& [e, t] : g_tracks) {
        if (u.buffs) {
            read_buffs(e, &buffs);
            if (buffs != t.buffs) {
                t.buffs = buffs;
                g_dirty = true;
            }
        }
        if (u.phase && g_off_phase >= 0) {
            uint32_t n = 0;
            auto* d = static_cast<uint8_t*>(component(e, kEnemyPhasesDyn, &n));
            uint32_t ph = 0;
            if (d && static_cast<uint32_t>(g_off_phase) + 16 <= n) {
                uint8_t g[16];
                std::memcpy(g, d + g_off_phase, 16);
                static const uint8_t zero[16] = {};
                if (std::memcmp(g, zero, 16) != 0) ph = fnv1a(std::string_view(reinterpret_cast<const char*>(g), 16));
            }
            if (ph != t.game_phase) {
                t.game_phase = ph;
                g_dirty = true;
            }
        }
    }
}

void publish_snapshot() {
    uint32_t cap = 64;
    while (cap < g_tracks.size() * 2 + 1) cap <<= 1;
    Snapshot& s = g_snap[g_next];
    g_next = (g_next + 1) % 3;
    s.rows.assign(cap, Row{});
    s.mask = cap - 1;
    s.count = static_cast<uint32_t>(g_tracks.size());
    s.picks = g_picks;
    size_t buffs = 0, conds = 0;
    for (const auto& [e, t] : g_tracks) buffs += t.buffs.size(), conds += t.conds.size();
    s.buffs.clear();
    s.conds.clear();
    s.buffs.reserve(buffs);  // the rows point into them: neither moves from here on
    s.conds.reserve(conds);
    for (const auto& [e, t] : g_tracks) {
        uint32_t i = (e * 2654435761u) & s.mask;
        while (s.rows[i].e) i = (i + 1) & s.mask;
        Row& r = s.rows[i];
        r.e = e;
        r.phase = t.phase;
        r.game_phase = t.game_phase;
        r.buffs = s.buffs.data() + s.buffs.size();
        r.nbuffs = static_cast<uint32_t>(t.buffs.size());
        s.buffs.insert(s.buffs.end(), t.buffs.begin(), t.buffs.end());
        r.conds = s.conds.data() + s.conds.size();
        for (const Cond& c : t.conds)
            if (c.known) s.conds.push_back(static_cast<uint64_t>(c.slot) << 1 | (c.value ? 1 : 0)), ++r.nconds;
        if (!t.overrides.empty()) {
            const Owned& o = t.overrides.back();
            r.has_override = 1;
            r.forced = static_cast<int16_t>(o.forced);
            r.allow = o.allow;
        }
    }
    g_pub.store(&s, std::memory_order_release);
}

bool push_work(uint32_t kind, KilnEntity e, uint32_t id, KilnEntity target, uint64_t life = 0, uint64_t target_life = 0) {
    if (g_work.size() >= kMaxQueue) {
        g_queue_dropped.fetch_add(1, std::memory_order_relaxed);
        if (kind == KILN_RULE_WORK_ACTION) S.actions_dropped.fetch_add(1, std::memory_order_relaxed);
        return false;  // dropped: what is asked only once stays unasked
    }
    return g_work.push_back(Work{{kind, e, id, target, g_step}, life, target_life}), true;
}

// kiln.world's frame ai.target binder, resolved at first use and asked again while it is not there (tick)
const KilnWorldAiTargetInternalApi* target_api() {
    if (g_target_api || !g_api || !g_api->service) return g_target_api;
    const auto* t = static_cast<const KilnWorldAiTargetInternalApi*>(
        g_api->service(kstr(KILN_WORLD_AITARGET_INTERNAL_SERVICE), KILN_WORLD_AITARGET_INTERNAL_VERSION));
    g_target_api = t && t->header.version == KILN_WORLD_AITARGET_INTERNAL_VERSION &&
                           t->header.size >= offsetof(KilnWorldAiTargetInternalApi, prefer_release) + sizeof(void*) && t->ready &&
                           t->prefer && t->prefer_release
                       ? t
                       : nullptr;
    return g_target_api;
}

// The public call can return only a result code. Preserve the binder's actionable reason in kiln.log (once per
// changed reason, also for a preference reasserted from Pre); never fall back to direct target writes.
bool target_ready(const char* api = "PreferTarget") {
    static std::string last_why;
    const auto* t = target_api();
    char why[256] = {};
    if (t && t->ready(why, sizeof why) == KILN_OK) {
        last_why.clear();
        return true;
    }
    const std::string reason = !t ? "kiln.internal.world.aitarget v1 is missing or incompatible (kiln-world.dll)"
                                : why[0] ? why : "kiln.world's ai.target binder is not ready";
    const std::string line = std::string(api) + " unavailable: " + reason;
    if (line != last_why) {
        KC_W("%s", line.c_str());
        last_why = line;
    }
    return false;
}

// enemy_combat_targets switches to its best candidate only once now passes DynamicAggro.nextAllowedTargetChangeTime: with
// that at "never" it keeps what SelectedTargets holds, and post_enemy_combat_targets fills in where that entity is. The
// binder selects the target (as the game does on a change) and arms that timer in the coming step, under `owner`.
KilnResult hold_target(KilnOwner owner, KilnEntity e, KilnEntity target) {
    if (!target_ready()) return KILN_ERR_UNAVAILABLE;
    return target_api()->prefer(owner, e, target, kstr(kPreferSource));
}

// The preference ends: the binder lets the timer go when no other claim holds it; the selection stays as it is.
void let_target_go(KilnOwner owner, KilnEntity e) {
    if (const auto* t = target_api()) t->prefer_release(owner, e, kstr(kPreferSource));
}

// A forget the binder ran (tick, in a Pre): its claim is done. The release itself waits for the next Pre (this runs inside
// the binder's own step).
void KILN_CALL on_forgot(const KilnAiTargetForgetResult*, void* user) {
    g_forgets_ran.push_back(static_cast<uint64_t>(reinterpret_cast<uintptr_t>(user)));
}

// The claims of forgets that ran go back to the binder (tick, Pre): no write, only the claims end.
void hand_over_forgets() {
    if (g_forgets_ran.empty()) return;
    std::vector<uint64_t> holds;
    for (const uint64_t h : g_forgets_ran)
        if (g_forgets.erase(h)) holds.push_back(h);  // one an owner's removal released already is skipped
    g_forgets_ran.clear();
    if (holds.empty()) return;
    if (const auto* t = target_api()) t->forget_release(g_owner, holds.data(), static_cast<uint32_t>(holds.size()));
}

void ai_switch_write(KilnEntity e, bool on) {
    if (g_off_enabled < 0) return;
    uint32_t n = 0;
    auto* d = static_cast<uint8_t*>(component(e, H::Dyn, &n));
    if (!d || static_cast<uint32_t>(g_off_enabled) >= n) return;
    uint8_t prev = 0;
    const bool was_on = seh_read(d + g_off_enabled, &prev, 1) && prev != 0;
    const uint8_t v = on ? 1 : 0;
    if (seh_write(d + g_off_enabled, &v, 1) && !on && was_on) brains_stop_walker(e);
}

}  // namespace

int64_t rules_ai_switch_offset() { return g_off_enabled; }
bool rules_ai_off(KilnEntity e) {
    auto it = g_ai_off.find(e);
    return it != g_ai_off.end() && !it->second.empty();
}

void rules_lifetime_init() {
    KilnHandle h = 0;
    if (g_api->size < offsetof(KilnApi, subscribe_world) + sizeof(g_api->subscribe_world) ||
        !g_api->feature || !g_api->feature(kstr("world.lifecycle")) || !g_api->subscribe_world || L.world_storage <= 0 ||
        !gf::spawn::destroyEntity::is_resolved() ||
        g_api->subscribe_world(g_owner, &on_rules_world, nullptr, &h) != KILN_OK) return;
    subs().life_destroy = gf::spawn::destroyEntity::observe(g_owner, &on_life_destroy, 0, 0, "spawn/DestroyEntity");
}

void rules_lifetime_unload(void*) {
    clear_rule_work();
    g_attack_hooks.store(false, std::memory_order_release);
    g_rule_hooks.store(false, std::memory_order_release);
    auto& s = subs();
    s.life_destroy.reset();
    s.start.reset();
    s.find.reset();
    s.available.reset();
    s.select.reset();
    s.action.reset();
    s.constraint.reset();
}

void rules_resolve() {
    const auto feat = [](const char* name) { return g_api->feature(KilnStr{name, std::strlen(name)}); };
    int64_t v = 0;
    if (g_api->constant(kstr("creatures/ctx.arsenal"), &v) == KILN_OK) g_ctx_arsenal = v;
    g_rule_resolved = feat("creatures.rules") && L.ctx_dyn >= 0 &&
                      gf::creatures::constraintEval::is_resolved() &&
                      gf::creatures::actionExec::is_resolved();
    g_attack_resolved = feat("creatures.attacks") && g_ctx_arsenal >= 0 && L.ctx_dyn >= 0 &&
                        gf::creatures::selectAttack::is_resolved() &&
                        gf::creatures::attackAvailable::is_resolved() &&
                        gf::creatures::findAttackBySequence::is_resolved() &&
                        gf::creatures::setCurrentAttack::tap_entry::is_resolved() &&
                        gf::creatures::beginAttack::is_resolved();
}

// Offsets by name, from the game's reflection. Called once the reflection works; missing ones turn off what needs them.
void rules_read_layout() {
    TypeInfo t;
    std::string err;
    FieldRef f;
    if (type_info("keen::ecs::DynamicEnemy01BehaviorState", &t, &err)) {
        if (resolve_path(t, "enabled", &f, &err)) g_off_enabled = f.offset;
        if (resolve_path(t, "currentBehaviorIndex", &f, &err)) g_off_behavior_index = f.offset;
    }
    if (type_info("keen::ecs::DynamicEnemyPhases", &t, &err) && resolve_path(t, "currentPhase", &f, &err))
        g_off_phase = f.offset;
    if (type_info("keen::ecs::BuffContainer", &t, &err)) {
        static const struct {
            const char* name;
            uint32_t count;
        } lists[5] = {{"foodBuffs", 4}, {"genericBuffs", 16}, {"genericDebuffs", 16}, {"restedBuff", 1}, {"terrainDebuff", 1}};
        FieldRef id, cl;
        if (resolve_path(t, "genericBuffs[1].typeId", &id, &err) && resolve_path(t, "genericBuffs[0].typeId", &f, &err) &&
            resolve_path(t, "genericBuffs[0].cleansed", &cl, &err)) {
            g_buff_stride = static_cast<int64_t>(id.offset) - f.offset;
            g_buff_cleansed = static_cast<int64_t>(cl.offset) - f.offset;
            for (int i = 0; i < 5; ++i) {
                const std::string path = std::string(lists[i].name) + "[0].typeId";
                if (resolve_path(t, path, &f, &err)) g_buff_lists[i] = BuffList{static_cast<int64_t>(f.offset), lists[i].count};
            }
        }
    }
    KC_I("rules: layout: AI switch +0x%llx, behaviour index +0x%llx, phase +0x%llx, buff stride %lld",
         static_cast<unsigned long long>(g_off_enabled), static_cast<unsigned long long>(g_off_behavior_index),
         static_cast<unsigned long long>(g_off_phase), static_cast<long long>(g_buff_stride));
}

bool rules_dispatcher_resolved() { return g_rule_resolved; }
bool rules_attacks_resolved() { return g_attack_resolved; }

bool rules_ensure_hooks() {
    if (g_rule_hooks.load(std::memory_order_acquire)) return true;
    if (!rules_dispatcher_resolved()) return false;
    auto& s = subs();
    if (s.constraint && s.action) {  // kept in through an idle spell: they answer again
        g_rule_hooks.store(true, std::memory_order_release);
        return true;
    }
    if (g_rule_rounds >= kMaxRounds) return false;  // only failed installs get here: stop adding links
    ++g_rule_rounds;
    const uint64_t t0 = GetTickCount64();
    s.constraint = gf::creatures::constraintEval::override_fn(g_owner, &on_constraint, 0, 0, "creatures/ConstraintEval");
    if (!s.constraint) {
        KC_W("rules: the hook on ConstraintEval failed (%d)", static_cast<int>(s.constraint.status()));
        return false;
    }
    s.action = gf::creatures::actionExec::override_fn(g_owner, &on_action, 0, 0, "creatures/ActionExec");
    if (!s.action) {
        KC_W("rules: the hook on ActionExec failed (%d)", static_cast<int>(s.action.status()));
        s.constraint.reset();
        return false;
    }
    g_rule_hooks.store(true, std::memory_order_release);
    KC_I("rules: constraint and action hooks installed (%llu ms)", static_cast<unsigned long long>(GetTickCount64() - t0));
    return true;
}

bool rules_ensure_attack_hooks() {
    if (g_attack_hooks.load(std::memory_order_acquire)) return true;
    if (!rules_attacks_resolved()) return false;
    // The hooks read attack records (forced pick, refused follow-ups and sequences): no layout, no hooks.
    if (!arsenal_layout_ready()) return false;
    // The rule-played sequence check sits in the action hook.
    if (rules_dispatcher_resolved() && !rules_ensure_hooks()) return false;
    auto& s = subs();
    if (s.select && s.available && s.find && s.start) {  // kept in through an idle spell
        g_attack_hooks.store(true, std::memory_order_release);
        return true;
    }
    if (g_attack_rounds >= kMaxRounds) return false;  // only failed installs get here: stop adding links
    ++g_attack_rounds;
    const uint64_t t0 = GetTickCount64();
    s.select = gf::creatures::selectAttack::override_fn(g_owner, &on_select, 0, 0, "creatures/SelectAttack");
    if (!s.select) {
        KC_W("rules: the hook on SelectAttack failed (%d)", static_cast<int>(s.select.status()));
        return false;
    }
    s.available = gf::creatures::attackAvailable::override_fn(g_owner, &on_available, 0, 0, "creatures/AttackAvailable");
    if (!s.available) {
        KC_W("rules: the hook on AttackAvailable failed (%d)", static_cast<int>(s.available.status()));
        s.select.reset();
        return false;
    }
    s.find = gf::creatures::findAttackBySequence::after(g_owner, &on_find, 0, 0, "creatures/FindAttackBySequence");
    if (!s.find) {
        KC_W("rules: the hook on FindAttackBySequence failed (%d)", static_cast<int>(s.find.status()));
        s.available.reset();
        s.select.reset();
        return false;
    }
    s.start = gf::creatures::setCurrentAttack::tap_entry::modify(g_owner, &on_start, 0, 0, "creatures/SetCurrentAttack");
    if (!s.start) {
        KC_W("rules: the tap on SetCurrentAttack failed (%d)", static_cast<int>(s.start.status()));
        s.find.reset();
        s.available.reset();
        s.select.reset();
        return false;
    }
    g_attack_hooks.store(true, std::memory_order_release);
    KC_I("rules: attack hooks installed (%llu ms)", static_cast<unsigned long long>(GetTickCount64() - t0));
    return true;
}

// Called in Pre when no job runs. Nothing left uses the hooks: unsubscribe (resetting each Subscription). A set
// installed kMaxRounds times keeps its subscriptions parked (passing through while idle) instead of churning handles.
void rules_unhook_if_idle() {
    const bool rule_on = g_rule_hooks.load(std::memory_order_acquire);
    const bool attack_on = g_attack_hooks.load(std::memory_order_acquire);
    if (!rule_on && !attack_on) return;
    const RuleUses u = arsenal_uses();
    const bool handlers = live_handlers() != 0;
    bool overrides = !g_picks.empty();
    for (const auto& [e, t] : g_tracks) overrides |= !t.overrides.empty();
    const bool need_attacks = overrides || u.attack_action;
    const bool need_rules = need_attacks || handlers || u.any_kiln;
    auto& s = subs();
    if (attack_on && !need_attacks && g_attack_rounds >= kMaxRounds) {
        g_attack_hooks.store(false, std::memory_order_release);
        static bool said = false;
        if (!said) said = true, KC_I("rules: attack hooks idle; their links stay in from now on (%u installs)", g_attack_rounds);
    } else if (attack_on && !need_attacks) {
        g_attack_hooks.store(false, std::memory_order_release);
        s.start.reset();
        s.find.reset();
        s.available.reset();
        s.select.reset();
        KC_I("rules: attack hooks removed");
    }
    if (rule_on && !need_rules && g_rule_rounds >= kMaxRounds) {
        g_rule_hooks.store(false, std::memory_order_release);
        static bool said = false;
        if (!said) said = true, KC_I("rules: constraint and action hooks idle; their links stay in from now on (%u installs)", g_rule_rounds);
    } else if (rule_on && !need_rules) {
        g_rule_hooks.store(false, std::memory_order_release);
        s.action.reset();
        s.constraint.reset();
        KC_I("rules: constraint and action hooks removed");
    }
}

void rules_pre_work() {
    LARGE_INTEGER t0{};
    QueryPerformanceCounter(&t0);
    if (subs().life_destroy) g_life_storage.store(world() + static_cast<uintptr_t>(L.world_storage), std::memory_order_release);
    std::vector<Want> wants;
    {
        std::lock_guard lock(g_want_mu);
        wants.swap(g_want);
    }
    for (const Want& w : wants) {
        if (w.kind == W_ACTION) {
            if (!w.life && !g_life_warned) {
                g_life_warned = true;
                KC_W("rules: entity lifetime observer unavailable; queued actions use entity IDs without lifetime checks");
            }
            push_work(KILN_RULE_WORK_ACTION, w.e, w.id, w.target, w.life, w.target_life);
            continue;
        }
        auto [it, fresh] = g_tracks.try_emplace(w.e);
        if (fresh) g_dirty = true;
        Track& t = it->second;
        switch (w.kind) {
            case W_CONDITION: {
                Cond& c = t.cond(w.id);
                if (!c.asked) c.asked = push_work(KILN_RULE_WORK_CONDITION, w.e, w.id, 0);
                break;
            }
            case W_PICK:
                if (!t.pick_asked) t.pick_asked = push_work(KILN_RULE_WORK_PICK, w.e, 0, 0);
                break;
            case W_PHASE:
                if (t.phase != w.id) {
                    t.phase = w.id;
                    g_dirty = true;
                }
                break;
            default: break;
        }
    }
    // a new server world: the old one's preferences end with it, without a call (the binder dropped their claims)
    const uintptr_t w = world();
    const bool stopped = g_prefer_world_gone.exchange(false, std::memory_order_acq_rel);
    if (stopped || (g_prefer_world && w != g_prefer_world)) {
        g_prefer.clear();
        // kiln: so do the AI switches and per-creature tracks: their entity ids name other creatures in the next world
        // (saved entities come back with the storage counter), and nothing of the old world may be written into them
        g_ai_off.clear();
        if (!g_tracks.empty()) {
            g_tracks.clear();
            g_dirty = true;
            refresh_override_flag();
        }
        g_queue_dropped.store(0, std::memory_order_relaxed);
        g_queue_drop_warned = false;
    }
    if (const uint64_t dropped = g_queue_dropped.load(std::memory_order_relaxed); dropped > 0 && !g_queue_drop_warned) {
        g_queue_drop_warned = true;
        KC_W("rules: queue reached its %zu-item per-step cap and dropped %llu item(s)",
             kMaxQueue, static_cast<unsigned long long>(dropped));
    }
    g_prefer_world = w;
    if (stopped || (g_forget_world && w != g_forget_world)) {
        g_forgets.clear();  // the binder dropped the old world's claims and never reports its forgets
        g_forgets_ran.clear();
    }
    g_forget_world = w;
    hand_over_forgets();
    if (!g_prefer.empty()) {
        const uint64_t now = GetTickCount64();
        for (auto it = g_prefer.begin(); it != g_prefer.end();) {
            const bool alive = entity_exists(it->first);
            if (!alive || now >= it->second.until_ms || !entity_exists(it->second.target)) {
                let_target_go(it->second.owner, it->first);  // its owner's claim ends; the selection stays
                it = g_prefer.erase(it);
                continue;
            }
            hold_target(it->second.owner, it->first, it->second.target);  // the stored calling owner's claim
            ++it;
        }
    }
    if (g_step % kGoneCheckSteps == 0) {
        for (auto it = g_tracks.begin(); it != g_tracks.end();) {
            if (entity_exists(it->first) || !push_work(KILN_RULE_WORK_GONE, it->first, 0, 0)) {
                ++it;
                continue;
            }
            it = g_tracks.erase(it);
            g_dirty = true;
        }
        refresh_override_flag();
        for (auto it = g_ai_off.begin(); it != g_ai_off.end();) {
            if (!entity_exists(it->first)) {
                it = g_ai_off.erase(it);
                continue;
            }
            ai_switch_write(it->first, false);  // kept off: the game may turn it back on
            ++it;
        }
    }
    if (g_step % kRefreshSteps == 0 && !g_tracks.empty()) refresh_tables();
    else if (g_step % kRefreshSteps == 0) {
        const RuleUses u = arsenal_uses();
        if (u.time && g_time) {
            KilnTimeState st{};
            st.size = sizeof st;
            if (g_time->get(&st) == KILN_OK) g_hour.store(static_cast<float>(st.hours), std::memory_order_relaxed);
        } else if (u.time) {
            refresh_tables();
        }
    }
    LARGE_INTEGER t1{}, f{};
    QueryPerformanceCounter(&t1);
    QueryPerformanceFrequency(&f);
    S.pre_ns.fetch_add(static_cast<uint64_t>((t1.QuadPart - t0.QuadPart) * 1000000000 / f.QuadPart), std::memory_order_relaxed);
    S.pre_calls.fetch_add(1, std::memory_order_relaxed);
}

void rules_publish() {
    if (!g_dirty) return;
    LARGE_INTEGER t0{};
    QueryPerformanceCounter(&t0);
    g_dirty = false;
    publish_snapshot();
    LARGE_INTEGER t1{}, f{};
    QueryPerformanceCounter(&t1);
    QueryPerformanceFrequency(&f);
    S.pre_ns.fetch_add(static_cast<uint64_t>((t1.QuadPart - t0.QuadPart) * 1000000000 / f.QuadPart), std::memory_order_relaxed);
}

bool rules_wants_listener() { return !g_work.empty() || g_pump.load(std::memory_order_relaxed) != 0; }

// bugs-1206 (services/owner_retire.h, owner-retire-p2): owner's job handlers go, and their ids are free for another
// owner. Any thread, never waits: the owner-retiring observer's admission part (after kiln::retire::mark) and part of
// release_owner. A registration racing it makes its final revoked check under g_handler_mu: refused, or stored first and
// taken here. A job thread that loaded a handler just before finishes that one call inside the running sim step.
void rules_close_owner(KilnOwner owner) {
    if (!owner) return;
    std::lock_guard lock(g_handler_mu);
    for (uint32_t i = 0; i < g_handlers.count(); ++i)
        if (Handler& h = *g_handlers.at(i); h.owner == owner) {
            h.fn.store(nullptr, std::memory_order_release);
            h.owner = 0;
        }
}

void rules_release_owner(KilnOwner owner) {
    for (auto& [e, t] : g_tracks) {
        const size_t before = t.overrides.size();
        std::erase_if(t.overrides, [&](const Owned& o) { return o.owner == owner; });
        if (t.overrides.size() != before) g_dirty = true, t.pick_asked = false;  // as when it clears one itself
    }
    rules_close_owner(owner);
    if (std::erase_if(g_picks, [&](const PickEntry& p) { return p.owner == owner; })) g_dirty = true;
    refresh_override_flag();
    for (auto it = g_prefer.begin(); it != g_prefer.end();) {
        if (it->second.owner == owner) {
            let_target_go(owner, it->first);  // the claim ends; the selection stays
            it = g_prefer.erase(it);
        } else {
            ++it;
        }
    }
    // forgets of the owner that have not run (or not been handed back yet): the binder stops them, their claims end
    {
        std::vector<uint64_t> holds;
        for (auto it = g_forgets.begin(); it != g_forgets.end();) {
            if (it->second == owner) {
                holds.push_back(it->first);
                it = g_forgets.erase(it);
            } else {
                ++it;
            }
        }
        if (!holds.empty())
            if (const auto* t = target_api()) t->forget_release(g_owner, holds.data(), static_cast<uint32_t>(holds.size()));
    }
    for (auto it = g_ai_off.begin(); it != g_ai_off.end();) {
        std::erase(it->second, owner);
        if (it->second.empty()) {
            const KilnEntity e = it->first;
            it = g_ai_off.erase(it);
            ai_switch_write(e, brains_switch_for(e));  // a villager with a body: his brain's value (brains.cpp)
        } else {
            ++it;
        }
    }
    arsenal_release_owner(owner);
}

uint32_t KILN_CALL rules_drain_api(KilnRuleWork* out, uint32_t capacity) {
    if (!on_tick() || !out) return 0;
    uint32_t n = 0;
    while (!g_work.empty() && n < capacity) {
        const Work w = g_work.front();
        g_work.pop_front();
        const auto alive = [](KilnEntity e, uint64_t life) {
            if (!life) return true;  // unknown build: preserve the previous behaviour
            std::lock_guard lock(g_want_mu);
            auto it = g_lives.find(e);
            return it != g_lives.end() && it->second == life && entity_exists(e);
        };
        if (w.work.kind == KILN_RULE_WORK_ACTION &&
            (!alive(w.work.entity, w.life) || !alive(w.work.target, w.target_life))) {
            S.actions_dropped.fetch_add(1, std::memory_order_relaxed);
            KC_D("rules: dropped queued action %u for entity %u: entity or target lifetime changed", w.work.id, w.work.entity);
            continue;
        }
        out[n++] = w.work;
    }
    return n;
}

KilnResult KILN_CALL rules_condition_set_api(KilnEntity e, uint32_t slot, uint32_t value) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!e) return KILN_ERR_INVALID_ARGUMENT;
    auto [it, fresh] = g_tracks.try_emplace(e);
    Cond& c = it->second.cond(slot);
    if (fresh || !c.known || c.value != (value != 0)) g_dirty = true;
    c.asked = c.known = true;
    c.value = value != 0;
    return KILN_OK;
}

KilnResult KILN_CALL rules_condition_clear_api(uint32_t slot) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    for (auto& [e, t] : g_tracks)
        if (const auto at = t.find(slot); at != t.conds.end() && at->slot == slot) {
            t.conds.erase(at);
            g_dirty = true;
        }
    std::lock_guard lock(g_slot_mu);
    if (const auto it = g_slot_index.find(slot); it != g_slot_index.end()) {
        SlotCount& c = *g_slot_counts.at(it->second);
        c.evaluated.store(0, std::memory_order_relaxed);
        c.truthy.store(0, std::memory_order_relaxed);
    }
    return KILN_OK;
}

KilnResult KILN_CALL rules_condition_stats_api(uint32_t slot, uint64_t* evaluated, uint64_t* truthy) {
    std::lock_guard lock(g_slot_mu);
    const auto it = g_slot_index.find(slot);
    const SlotCount* c = it == g_slot_index.end() ? nullptr : g_slot_counts.at(it->second);
    if (evaluated) *evaluated = c ? c->evaluated.load(std::memory_order_relaxed) : 0;
    if (truthy) *truthy = c ? c->truthy.load(std::memory_order_relaxed) : 0;
    return KILN_OK;
}

// What a rule's payload carries beside its slot or handler id, for the job threads (arsenal.cpp writes it). Any thread.
uint32_t rules_condition_index(uint32_t slot) {
    std::lock_guard lock(g_slot_mu);
    const auto [it, fresh] = g_slot_index.try_emplace(slot, 0);
    if (fresh) it->second = g_slot_counts.add();
    return it->second;
}

uint32_t rules_job_index(uint32_t id) {
    std::lock_guard lock(g_handler_mu);
    const auto [it, fresh] = g_handler_index.try_emplace(id, 0);
    if (fresh) it->second = g_handlers.add();
    return it->second;
}

void KILN_CALL rules_pump_api(uint32_t flags) {
    g_pump.store(flags & 1, std::memory_order_relaxed);
    const bool timing = (flags & 2) != 0;
    if (timing && !g_tick_hz) {  // rdtsc ticks per second, over 10 ms, once
        LARGE_INTEGER f{}, a{}, b{};
        QueryPerformanceFrequency(&f);
        const uint64_t t0 = __rdtsc();
        QueryPerformanceCounter(&a);
        do QueryPerformanceCounter(&b);
        while (b.QuadPart - a.QuadPart < f.QuadPart / 100);
        g_tick_hz = (__rdtsc() - t0) * 100;
    }
    g_timing.store(timing ? 1 : 0, std::memory_order_relaxed);
}

KilnResult KILN_CALL rules_phase_set_api(KilnEntity e, uint32_t phase) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!entity_exists(e)) return KILN_ERR_NOT_FOUND;
    auto [it, fresh] = g_tracks.try_emplace(e);
    if (fresh || it->second.phase != phase) g_dirty = true;
    it->second.phase = phase;
    return KILN_OK;
}

KilnResult KILN_CALL rules_phase_get_api(KilnEntity e, uint32_t* out) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    *out = 0;
    auto it = g_tracks.find(e);
    if (it != g_tracks.end()) *out = it->second.phase ? it->second.phase : it->second.game_phase;
    return KILN_OK;
}

KilnResult KILN_CALL rules_status_api(KilnRulesStatus* out) {
    if (!out || out->size < 8) return KILN_ERR_INVALID_ARGUMENT;
    KilnRulesStatus s{};
    s.size = sizeof s;
    s.writer = arsenal_writer_ready();
    s.dispatcher = rules_dispatcher_resolved();
    s.attacks = rules_attacks_resolved();
    s.rule_hooks = g_rule_hooks.load(std::memory_order_acquire);
    s.attack_hooks = g_attack_hooks.load(std::memory_order_acquire);
    s.ai_switch = g_off_enabled >= 0;
    s.arsenals = arsenal_count_kiln();
    s.tracked = on_tick() ? static_cast<uint32_t>(g_tracks.size()) : 0;
    if (on_tick()) {
        for (const auto& [e, t] : g_tracks) s.overrides += !t.overrides.empty();
        s.ai_off = static_cast<uint32_t>(g_ai_off.size());
    }
    s.handlers = live_handlers();
    arsenal_map_stats(&s.map_capacity, &s.map_count);
    s.constraints = S.constraints;
    s.constraints_true = S.constraints_true;
    s.actions = S.actions;
    s.actions_dropped = S.actions_dropped;
    s.selects = S.selects;
    s.selects_forced = S.selects_forced;
    s.selects_filtered = S.selects_filtered;
    s.picks_waiting = S.picks_waiting;
    s.followups_refused = S.followups_refused;
    s.starts = S.starts;
    s.starts_off_override = S.starts_off;
    s.sequences_refused = S.sequences_refused;
    s.pre_ns = S.pre_ns;
    s.pre_calls = S.pre_calls;
    s.job_ticks = S.job_ticks;
    s.job_calls = S.job_calls;
    s.job_tick_hz = g_tick_hz;
    const uint32_t keep = out->size;
    std::memcpy(out, &s, std::min<size_t>(keep, sizeof s));
    out->size = keep;
    return KILN_OK;
}

KilnResult KILN_CALL rules_job_handler_api(KilnOwner owner, uint32_t id, KilnRuleJobFn fn, void* user) {
    if (id == 0 || !owner) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t index = rules_job_index(id);
    {
        std::lock_guard lock(g_handler_mu);
        Handler& h = *g_handlers.at(index);
        if (fn && kiln::retire::gone(owner)) return KILN_ERR_REVOKED;  // bugs-1206: the final check, under the observer's lock
        // another owner's handler is neither replaced nor removed (a revoked generation's late removal keeps the next one's)
        if (h.owner && h.owner != owner) return fn ? KILN_ERR_INVALID_ARGUMENT : KILN_OK;
        if (h.fn.load(std::memory_order_relaxed) != fn || h.user.load(std::memory_order_relaxed) != user) {
            h.fn.store(nullptr, std::memory_order_release);  // job_handler: never this user with the function before
            h.user.store(user, std::memory_order_release);
        }
        h.fn.store(fn, std::memory_order_release);
        h.owner = fn ? owner : 0;
    }
    if (fn && on_tick() && !rules_ensure_hooks()) return KILN_ERR_UNAVAILABLE;
    return KILN_OK;
}

// ---- the job handlers read back (since 1.0; rules_job_handler_get, rules_job_handlers) ----
// Whose a handler id is, never its function or user. Any thread, under g_handler_mu only (the lock of the registrations and
// of the owner-retiring observer): a handler is there while it holds a function for an owner the core has not begun to
// revoke (rules_close_owner clears it at the revoke; a mark seen before that close is honoured too). Never creates an entry.
namespace {
bool job_handler_listed(const Handler& h) {
    return h.owner && h.fn.load(std::memory_order_relaxed) && !kiln::retire::gone(h.owner);
}

void job_handler_fill(KilnRuleJobHandlerInfo* out, uint32_t id, KilnOwner owner) {
    KilnRuleJobHandlerInfo r{};
    r.size = sizeof r;
    r.id = id;
    r.owner = owner;
    const uint32_t keep = out->size;  // the caller's size and the tail past this record's stay
    std::memcpy(out, &r, sizeof r);
    out->size = keep;
}
}  // namespace

KilnResult KILN_CALL rules_job_handler_get_api(uint32_t id, KilnRuleJobHandlerInfo* out) {
    if (id == 0 || !out || out->size < sizeof(KilnRuleJobHandlerInfo)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_handler_mu);
    const auto it = g_handler_index.find(id);
    const Handler* h = it != g_handler_index.end() ? g_handlers.at(it->second) : nullptr;
    if (!h || !job_handler_listed(*h)) return KILN_ERR_NOT_FOUND;
    job_handler_fill(out, id, h->owner);
    return KILN_OK;
}

KilnResult KILN_CALL rules_job_handlers_api(KilnRuleJobHandlerInfo* out, uint32_t capacity, uint32_t* count) {
    if (!count) return KILN_ERR_INVALID_ARGUMENT;
    if (capacity && (!out || out[0].size < sizeof(KilnRuleJobHandlerInfo))) return KILN_ERR_INVALID_ARGUMENT;
    std::vector<std::pair<uint32_t, KilnOwner>> held;
    {
        std::lock_guard lock(g_handler_mu);
        for (const auto& [id, index] : g_handler_index)
            if (const Handler* h = g_handlers.at(index); h && job_handler_listed(*h)) held.emplace_back(id, h->owner);
    }
    std::sort(held.begin(), held.end());
    *count = static_cast<uint32_t>(held.size());
    const uint32_t stride = capacity ? out[0].size : 0;
    auto* base = reinterpret_cast<uint8_t*>(out);
    for (uint32_t i = 0; i < capacity && i < held.size(); ++i) {
        auto* row = reinterpret_cast<KilnRuleJobHandlerInfo*>(base + static_cast<size_t>(i) * stride);
        row->size = stride;  // each row keeps the caller's stride as its size
        job_handler_fill(row, held[i].first, held[i].second);
    }
    return KILN_OK;
}

KilnResult KILN_CALL attack_override_api(KilnOwner owner, KilnEntity e, const KilnAttackOverride* o) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!owner || !e) return KILN_ERR_INVALID_ARGUMENT;
    if (!o) {
        auto it = g_tracks.find(e);
        if (it != g_tracks.end()) {
            std::erase_if(it->second.overrides, [&](const Owned& x) { return x.owner == owner; });
            it->second.pick_asked = false;
            g_dirty = true;
        }
        refresh_override_flag();
        return KILN_OK;
    }
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;  // bugs-1206 (owner_retiring)
    if (o->size < sizeof(KilnAttackOverride) || o->forced > 254 || o->forced < -1) return KILN_ERR_INVALID_ARGUMENT;
    if (!entity_exists(e)) return KILN_ERR_NOT_FOUND;
    if (!rules_ensure_attack_hooks()) return KILN_ERR_UNAVAILABLE;
    if (o->forced >= 0) {
        // Refuse what cannot be forced: no arsenal at all, or an arsenal without that attack. An arsenal the registry
        // does not have yet (written this step) is accepted; on the job thread a forced index the arsenal lacks falls
        // back to the game's own choice, as it does after an arsenal swap.
        const uint8_t* arsenal = nullptr;
        const KilnResult rc = arsenal_record_of(e, &arsenal);
        if (rc == KILN_ERR_UNAVAILABLE) return rc;
        uint32_t n = 0;
        if (rc == KILN_OK && seh_read(arsenal + AL.attacks + 4, &n, 4) && static_cast<uint32_t>(o->forced) >= n)
            return KILN_ERR_INVALID_ARGUMENT;
    }
    Track& t = g_tracks[e];
    std::erase_if(t.overrides, [&](const Owned& x) { return x.owner == owner; });
    t.overrides.push_back(Owned{owner, o->forced, o->allow});
    g_dirty = true;
    g_any_override.store(true, std::memory_order_relaxed);
    return KILN_OK;
}

KilnResult KILN_CALL attack_pick_arsenal_api(KilnOwner owner, const KilnGuid* arsenal, uint32_t enabled) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!owner || !arsenal) return KILN_ERR_INVALID_ARGUMENT;
    PickEntry id{0, 0, owner};
    std::memcpy(&id.lo, arsenal->b, 8);
    std::memcpy(&id.hi, arsenal->b + 8, 8);
    const auto at = std::lower_bound(g_picks.begin(), g_picks.end(), id);
    const bool have = at != g_picks.end() && *at == id;
    if (have && !enabled) {
        g_picks.erase(at);
        g_dirty = true;
        refresh_override_flag();
    }
    if (have || !enabled) return KILN_OK;
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;  // bugs-1206 (owner_retiring)
    if (!rules_ensure_attack_hooks()) return KILN_ERR_UNAVAILABLE;
    g_picks.insert(at, id);
    g_dirty = true;
    g_any_override.store(true, std::memory_order_relaxed);
    return KILN_OK;
}

KilnResult KILN_CALL ai_switch_api(KilnOwner owner, KilnEntity e, uint32_t enabled) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (g_off_enabled < 0) return KILN_ERR_UNAVAILABLE;
    if (!owner) return KILN_ERR_INVALID_ARGUMENT;
    if (!entity_exists(e)) return KILN_ERR_NOT_FOUND;
    if (!component(e, H::Dyn)) return KILN_ERR_UNAVAILABLE;
    auto it = g_ai_off.find(e);
    if (enabled) {
        if (it == g_ai_off.end()) return KILN_OK;
        std::erase(it->second, owner);
        if (it->second.empty()) {
            g_ai_off.erase(it);
            ai_switch_write(e, brains_switch_for(e));  // a villager with a body: his brain's value (brains.cpp)
        }
        return KILN_OK;
    }
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;  // bugs-1206 (owner_retiring)
    auto& owners = g_ai_off[e];
    std::erase(owners, owner);
    owners.push_back(owner);
    ai_switch_write(e, false);
    return KILN_OK;
}

KilnResult KILN_CALL ai_switch_get_api(KilnEntity e, uint32_t* out) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    if (g_off_enabled < 0) return KILN_ERR_UNAVAILABLE;
    uint32_t n = 0;
    auto* d = static_cast<uint8_t*>(component(e, H::Dyn, &n));
    if (!d) return entity_exists(e) ? KILN_ERR_UNAVAILABLE : KILN_ERR_NOT_FOUND;
    uint8_t v = 0;
    if (!seh_read(d + g_off_enabled, &v, 1)) return KILN_ERR_INTERNAL;
    *out = v != 0;
    return KILN_OK;
}

KilnResult KILN_CALL target_prefer_api(KilnOwner owner, KilnEntity e, KilnEntity target, float seconds) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!owner) return KILN_ERR_INVALID_ARGUMENT;
    if (!target) {  // a release ends the claim whether or not the binder can write now
        auto it = g_prefer.find(e);
        if (it != g_prefer.end() && it->second.owner == owner) {
            let_target_go(owner, e);
            g_prefer.erase(it);
        }
        return KILN_OK;
    }
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;  // bugs-1206 (owner_retiring)
    // the binder writes every byte of it (no raw fallback): without it, or while it cannot apply, unavailable
    if (!target_ready()) return KILN_ERR_UNAVAILABLE;
    if (!entity_exists(e) || !entity_exists(target)) return KILN_ERR_NOT_FOUND;
    if (!component(e, kAggroDyn) || !component(e, H::Targets)) return KILN_ERR_UNAVAILABLE;
    const auto held = g_prefer.find(e);
    const KilnOwner replaced = held != g_prefer.end() && held->second.owner != owner ? held->second.owner : 0;
    if (const KilnResult rc = hold_target(owner, e, target); rc != KILN_OK) {
        // The binder installs the claim before admission to its bounded frame queue. A queue refusal retains no
        // expiry here, so end that attempted owner's claim now rather than letting it hold the timer indefinitely.
        if (rc == KILN_ERR_BUFFER_TOO_SMALL) let_target_go(owner, e);
        return rc;
    }
    g_prefer_world = world();
    // NaN holds no time; an endless or huge hold is held for 30 years (until let go): never a float cast out of range
    constexpr double kLongestHoldSeconds = 30.0 * 365 * 24 * 3600;
    const double hold = seconds > 0 ? std::min(static_cast<double>(seconds), kLongestHoldSeconds) : 0.0;
    g_prefer[e] = Prefer{owner, target, GetTickCount64() + static_cast<uint64_t>(hold * 1000.0)};
    if (replaced) let_target_go(replaced, e);  // after the new claim: the timer is never let go in between
    return KILN_OK;
}

// target_forget (since 0.2.0-dev.33.2): `e` forgets `target` through the binder's forget, one claim under the calling owner.
// What it changes (the DynamicAggro slots naming target, a selection naming it unless a preference holds it) is the binder's,
// recorded under frame[e:<creature>].ai.target; whether `e` picks `target` again when it senses it again is not (the faction
// pair is: kiln.npcai pair_set).
KilnResult KILN_CALL target_forget_api(KilnOwner owner, KilnEntity e, KilnEntity target) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!owner || !e || !target) return KILN_ERR_INVALID_ARGUMENT;
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;  // bugs-1206 (owner_retiring)
    if (!target_ready("ForgetTarget")) return KILN_ERR_UNAVAILABLE;
    const auto* t = target_api();
    if (!t || !t->forget || !t->forget_release) return KILN_ERR_UNAVAILABLE;
    if (!entity_exists(e)) return KILN_ERR_NOT_FOUND;  // `target` may be gone: the slots naming it are cleared all the same
    const uint64_t hold = ++g_forget_seq;
    const KilnAiTargetClaim claim{hold, owner};
    const KilnAiTargetSheltered what{target, 1, &claim};
    const KilnResult rc = t->forget(g_owner, e, &what, 1, kstr(kForgetSource), &on_forgot,
                                    reinterpret_cast<void*>(static_cast<uintptr_t>(hold)));
    if (rc != KILN_OK) {
        // the binder installs the claim before admission to its bounded queue: a refused forget leaves none of ours behind
        t->forget_release(g_owner, &hold, 1);
        return rc;
    }
    g_forgets.emplace(hold, owner);
    g_forget_world = world();  // the world these claims belong to (a new one drops them)
    return KILN_OK;
}

// BehaviorUpdate(ctx), armed once an arsenal got fewer rules: a creature can still hold the index of a rule that is gone,
// and the function that continues a running rule does not check it against the list.
void rules_behavior_guard(uint8_t* ctx) {
    if (g_off_behavior_index < 0 || g_ctx_arsenal < 0 || !AL.rule_size) return;
    uint8_t* dyn = nullptr;
    uint8_t* arsenal = nullptr;
    std::memcpy(&dyn, ctx + L.ctx_dyn, 8);
    std::memcpy(&arsenal, ctx + g_ctx_arsenal, 8);
    if (!dyn) return;
    const uint8_t index = dyn[g_off_behavior_index];
    if (index == 0xFF) return;
    uint32_t count = 0;
    if (arsenal) std::memcpy(&count, arsenal + AL.rules + 4, 4);
    if (index >= count) {
        const uint16_t none = 0xFFFF;
        std::memcpy(dyn + g_off_behavior_index, &none, 2);
    }
}

}  // namespace kcr
