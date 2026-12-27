// SPDX-License-Identifier: MIT
// A blow that lasts several steps, with and without a hit handler (0.2.0-dev.33.31): the game's step order (the programs,
// then the conclusion that applies their hits and records them) around kiln.combat's own hold, put-back and "already hit?"
// answer, cut out of combat.cpp by run.sh. An attack that hits each target once asks that question in each step it touches
// the target, without the record's ignoreConsecutive (docs/re/combat.md "A held hit and the programs' own filter").
// The stand-in keeps the game's rules (server 27410843): the hit set holds the step of each hit (0x9ab040), a timed clear
// takes out the entries that old, each for itself (0x99d070), and one hit counts for the part it landed on and then for
// each parent the part passes it on to, up to the root target (0x199cf5..0x199d85).
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <map>
#include <mutex>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include "../damage_core.h"
#include "../heal_math.h"
#include "../damaged_capture.h"
#include "../hit_shape_damage.h"
#include "../hold_filter.h"
#include "services/kiln_combat.h"

using namespace kc;

static int g_fail = 0;
#define CHECK_EQ(got, want)                                                                                  \
    do {                                                                                                     \
        const long long g = (got), w = (want);                                                               \
        if (g != w) {                                                                                        \
            ++g_fail;                                                                                        \
            std::printf("FAIL %s:%d: %s = %lld, want %lld\n", __FILE__, __LINE__, #got, g, w);               \
        }                                                                                                    \
    } while (0)

// ---- what the code under test reads: a made-up record layout (the build's comes from sigdb) ------------------------
constexpr size_t kMaxHit = 0x200;
constexpr uint32_t kMaxImpactsPerTarget = 4;
constexpr uint32_t kKilnImpactTag = 0xCB000000u;
namespace HitOffsets {
constexpr int64_t position = 0x6C, direction = 0x84, weapon_category = 0xD8, damage_types = 0xDC, attack_category = 0xDF, reaction = 0xE0,
                  push_back = 0xE2, ignore_consecutive = 0x14D;
}
static const damage::HitLayout H = [] {
    damage::HitLayout h;
    h.size = 0x150, h.kind = 0x10, h.health_change = 0x90;
    h.target = 0x94, h.root_target = 0xA0, h.root_source = 0x9C, h.source = 0xA4, h.impact = 0xD4;
    return h;
}();
template <class T>
T get(const uint8_t* p, int64_t off) {
    T v;
    std::memcpy(&v, p + off, sizeof v);
    return v;
}
template <class T>
void put(uint8_t* p, int64_t off, T v) {
    std::memcpy(p + off, &v, sizeof v);
}

template <class T>
T& at(uint8_t* p, int64_t off) {
    return *reinterpret_cast<T*>(p + off);
}

#include "repeat_hold_materials.h"  // the hit's two materials (none here)
#include "repeat_hold_types.h"      // HitBuf, Held, Request, ReqState

// ---- kiln.combat's globals ------------------------------------------------------------------------------------------
std::mutex g_mu;
std::vector<Held> g_held_new, g_release;
PendingImpacts g_waiting;
std::atomic<bool> g_any_waiting{false};
std::vector<Request> g_requests;
std::unordered_map<uint64_t, ReqState> g_req_state;
std::vector<uint64_t> g_injected;
damaged::ActiveLandings g_active_landings;
hitshape::ActiveShapes g_active_hit_shapes;
std::atomic<const KilnHitShapesInternalApi*> g_hit_shapes{nullptr};
HoldFilter g_hold_filter;
std::atomic<bool> g_holding{false};
std::atomic<uint64_t> g_step{0}, c_unheld{0}, c_repeats{0}, c_held{0}, c_released{0}, c_deferred{0}, c_canceled{0}, c_modified{0}, c_kb{0}, c_kb_modified{0};
MaterialLayout ML;
uint64_t g_next_id = 1;
std::unordered_set<uint32_t> g_god, g_god_off;
std::atomic<uint32_t> g_god_count{0}, g_god_off_count{0};
thread_local size_t t_conclusion_depth = 0;

std::atomic<void*> g_system{nullptr};
static int g_world_system, g_other_system;  // this world's ImpactSystem and another's

namespace gf::combat::alreadyHit {
struct AfterEvent {
    void* impactSystem;
    uint32_t impactId, target;
    bool value;
    bool unwinding() const { return false; }
    bool result() const { return value; }
    void set_result(bool v) { value = v; }
};
}  // namespace gf::combat::alreadyHit
void on_already_hit_after(gf::combat::alreadyHit::AfterEvent& ev);

// ---- the game -------------------------------------------------------------------------------------------------------
struct Game {
    std::vector<uint8_t> pending;                    // the step's hit candidates
    std::map<std::pair<uint32_t, uint32_t>, int> hit;  // (impact, entity) -> the step it was applied: the impacts' hit sets
    std::unordered_map<uint32_t, int32_t> taken;     // entity -> damage it took
    std::unordered_map<uint32_t, int> applied;       // entity -> hits applied
    size_t count() const { return pending.size() / H.size; }
} game;
static bool kiln_answers = true;  // false: the game alone answers (kiln.combat before 0.2.0-dev.33.31)
struct Part {
    uint32_t parent;  // ImpactHierarchy
    bool passes;      // CombatFlags.propagateHits: a weak spot does, a piece of armour with health of its own does not
};
static std::unordered_map<uint32_t, Part> g_parts;
bool passes_hits_on(uint32_t e) { const auto p = g_parts.find(e); return p != g_parts.end() && p->second.passes; }
uint32_t parent_of(uint32_t e) { const auto p = g_parts.find(e); return p == g_parts.end() ? 0 : p->second.parent; }

// The game's alreadyHit, as every caller gets it: the game's set, then kiln.combat's answer.
bool already_hit(void*, uint32_t impact, uint32_t entity) {
    gf::combat::alreadyHit::AfterEvent ev{&g_world_system, impact, entity, game.hit.count({impact, entity}) != 0};
    if (kiln_answers) on_already_hit_after(ev);
    return ev.value;
}
bool read_list(const void*, uint8_t** data, uint64_t* count) {
    *data = game.pending.data(), *count = game.count();
    return true;
}
bool write_count(void*, uint64_t count) {
    game.pending.resize(count * H.size);
    return true;
}
bool read_u8(const void* p, uint8_t* out) {
    std::memcpy(out, p, 1);
    return true;
}
bool read_u32(const void* p, uint32_t* out) {
    std::memcpy(out, p, 4);
    return true;
}
bool read_i32(const void* p, int32_t* out) {
    std::memcpy(out, p, 4);
    return true;
}
bool copy_bytes(void* dst, const void* src, size_t n) {
    std::memcpy(dst, src, n);
    return true;
}
bool move_bytes(void* dst, const void* src, size_t n) {
    std::memmove(dst, src, n);
    return true;
}
bool inject(void*, const HitBuf& r) {
    game.pending.insert(game.pending.end(), r.b, r.b + H.size);
    return true;
}
void finalize_kill(HitBuf&) {}
const void* registry() { return nullptr; }
bool read_health(uintptr_t, const void*, uint32_t, int32_t* cur, int32_t* max) {
    *cur = *max = 100;
    return true;
}
namespace kc::damage {
void remember_event(uint64_t, const float*) {}
}  // namespace kc::damage

#include "repeat_hold_event.h"       // is_player_id; blank, fill_from_hit; Group
#include "repeat_hold_under_test.h"  // god_listed; pending_impacts, before_conclusion; hit_waiting, on_already_hit_after

// ---- the step, in the game's order ----------------------------------------------------------------------------------
struct Attack {
    uint32_t impact, target, root;
    int32_t damage;
    bool once;                  // the program asks "already hit?" before each hit
    bool ignore_consecutive;    // the record's flag: the conclusion asks too
    int clear_after = 0;        // clearConsecutiveHits' time, in steps (0: never)
    int from = 0, steps = 3;    // the steps it touches the target
};
struct Handler {
    bool listening = false;
    bool cancel = false;
    int32_t amount = -1;  // >= 0: what it sets
    int events = 0;
    int from = 0, until = 1000;  // the steps whose Pre calls it; it is added in the first and removed in the last
};

static void conclusion() {
    ++t_conclusion_depth;
    before_conclusion(nullptr, {});
    // one hit per (root target, impact), the largest; a repeat with ignoreConsecutive is skipped; god mode drops damage
    std::vector<const uint8_t*> kept;
    for (size_t i = 0; i < game.count(); ++i) {
        const uint8_t* r = game.pending.data() + i * H.size;
        auto same = std::find_if(kept.begin(), kept.end(), [&](const uint8_t* k) { return hit_group(k, H) == hit_group(r, H); });
        if (same == kept.end()) kept.push_back(r);
        else if (std::abs(get<int32_t>(r, H.health_change)) > std::abs(get<int32_t>(*same, H.health_change))) *same = r;
    }
    for (const uint8_t* r : kept) {
        const uint32_t t = get<uint32_t>(r, H.target), rt = get<uint32_t>(r, H.root_target), imp = get<uint32_t>(r, H.impact);
        if (r[HitOffsets::ignore_consecutive] && (already_hit(nullptr, imp, t) || (rt && already_hit(nullptr, imp, rt)))) continue;
        const int32_t hc = get<int32_t>(r, H.health_change);
        bool passes = false;
        for (uint32_t e = t, left = 6; e && left; --left) {
            if (!(hc < 0 && g_god.count(e))) {  // kiln.combat drops it there: neither recorded nor passed on by it
                game.hit[{imp, e}] = static_cast<int>(g_step.load());
                game.taken[e] += -hc;
                ++game.applied[e];
                passes = passes_hits_on(e);
            }
            if (e == rt || !passes) break;
            e = parent_of(e) ? parent_of(e) : rt;
        }
    }
    game.pending.clear();
    after_conclusion();
    --t_conclusion_depth;
}

// Kiln's Pre (combat.cpp on_pre_impl): its own code before and after the handlers. The list the game's question is answered
// from still holds the very hits that are judged here.
static void pre(Handler& h) {
    const int at_step = static_cast<int>(g_step.load());
    const bool called = h.listening && at_step >= h.from && at_step <= h.until;
    std::vector<Held> held;
    {
        std::lock_guard lock(g_mu);
        held.swap(g_held_new);
    }
    const uint32_t interest = called ? KILN_COMBAT_MASK(KILN_COMBAT_HURT) : 0;
    const uintptr_t w = 1;
    const struct { uint64_t step; } now{g_step.load()}, *tick = &now;
    std::vector<KilnCombatEvent> events;
#include "repeat_hold_pre_report.h"
    for (KilnCombatEvent& ev : events) {
        ++h.events;
        if (h.cancel) ev.canceled = 1;
        if (h.amount >= 0) ev.amount = h.amount;
    }
#include "repeat_hold_pre_decide.h"
    g_holding = called && at_step < h.until;
}

static void run(std::vector<Attack> attacks, Handler& h, int steps = 12, const Request* request = nullptr) {
    game = Game{};
    g_held_new.clear(), g_release.clear(), g_requests.clear(), g_req_state.clear(), g_injected.clear();
    note_waiting();
    g_system = &g_world_system;
    g_holding = false;
    if (request) g_requests.push_back(*request), g_req_state[request->id].st.state = KILN_HIT_QUEUED;
    for (int step = 0; step < steps; ++step) {
        g_step = step;
        pre(h);
        for (const Attack& a : attacks) {  // impact_simulation
            if (step < a.from || step >= a.from + a.steps) continue;
            if (a.clear_after)
                std::erase_if(game.hit, [&](const auto& x) { return x.first.first == a.impact && step - x.second >= a.clear_after; });
            if (a.once && already_hit(nullptr, a.impact, a.target)) continue;
            HitBuf r{};
            put<uint32_t>(r.b, H.target, a.target);
            put<uint32_t>(r.b, H.root_target, a.root);
            put<uint32_t>(r.b, H.impact, a.impact);
            put<int32_t>(r.b, H.health_change, a.damage == INT32_MIN ? INT32_MIN : -a.damage);
            r.b[HitOffsets::ignore_consecutive] = a.ignore_consecutive;
            inject(nullptr, r);
        }
        conclusion();
    }
}

constexpr uint32_t kDoll = 17887, kOther = 17888, kWeakSpot = 17889, kLimb = 17890, kArmour = 17891, kHead = 17892;

int main() {
    const Attack once{0x501, kDoll, kDoll, 10, true, false};
    Handler none;
    run({once}, none);
    CHECK_EQ(game.applied[kDoll], 1);  // the game alone: one blow, one hit

    // the stand-in shows the defect: held, the hit is not recorded yet when the program asks again, and lands twice
    Handler quiet{true};
    kiln_answers = false;
    run({once}, quiet);
    CHECK_EQ(game.applied[kDoll], 2);
    CHECK_EQ(quiet.events, 2);
    kiln_answers = true;

    Handler watch{true};
    run({once}, watch);
    CHECK_EQ(game.applied[kDoll], 1);
    CHECK_EQ(game.taken[kDoll], 10);
    CHECK_EQ(watch.events, 1);

    Handler change{true, false, 25};  // a changed amount lands once
    Attack extreme = once;
    extreme.damage = INT32_MIN;  // the raw health delta can have no positive int32 counterpart
    Handler changed_extreme{true, false, 20};
    run({extreme}, changed_extreme);
    CHECK_EQ(changed_extreme.events, 1);
    CHECK_EQ(game.taken[kDoll], 20);
    run({once}, change);
    CHECK_EQ(game.applied[kDoll], 1);
    CHECK_EQ(game.taken[kDoll], 25);
    CHECK_EQ(change.events, 1);

    Handler zero{true, false, 0};  // Amount = 0 ends the blow
    run({once}, zero);
    CHECK_EQ(game.taken[kDoll], 0);
    CHECK_EQ(zero.events, 1);

    Handler cancel{true, true};  // canceled: offered again in each step the blow stays on the target
    run({once}, cancel);
    CHECK_EQ(game.applied[kDoll], 0);
    CHECK_EQ(cancel.events, 3);

    g_god.insert(kDoll), g_god_count = 1;  // god mode: never recorded, offered in each step, no damage
    Handler god{true};
    run({once}, god);
    CHECK_EQ(game.applied[kDoll], 0);
    CHECK_EQ(god.events, 3);
    g_god.clear(), g_god_count = 0;

    // A real second blow is never swallowed. Ball Lightning: 500 ms, 13 steps of 40 ms, on one, two and five targets. The
    // game counts the time from when a tick is applied, a step later for a held one: each tick comes 14 steps after the last.
    for (const uint32_t targets : {1u, 2u, 5u}) {
        std::vector<Attack> ball;
        for (uint32_t i = 0; i < targets; ++i) {
            Attack a = once;
            a.target = a.root = kDoll + 100 + i, a.steps = 100, a.clear_after = 13;
            ball.push_back(a);
        }
        run(ball, none, 110);
        for (const Attack& a : ball) CHECK_EQ(game.applied[a.target], 8);  // steps 0, 13, ... 91
        run(ball, watch = Handler{true}, 110);
        for (const Attack& a : ball) CHECK_EQ(game.applied[a.target], 8);  // steps 0, 14, ... 98
        CHECK_EQ(watch.events, 8 * static_cast<int>(targets));
        kiln_answers = false;
        run(ball, watch = Handler{true}, 110);
        for (const Attack& a : ball) CHECK_EQ(game.applied[a.target], 14);  // steps 0, 1, 15, 16, ...: each tick twice
        kiln_answers = true;
    }

    // an attack without the filter (damage over time) keeps every hit,
    Attack burn = once;
    burn.once = false, burn.steps = 6;
    run({burn}, none);
    CHECK_EQ(game.applied[kDoll], 6);
    run({burn}, watch = Handler{true});
    CHECK_EQ(game.applied[kDoll], 6);

    // another target of the same impact, another impact on the same target and a later blow are hits of their own,
    Attack other = once, second = once, later = once;
    other.target = other.root = kOther, other.from = 1;
    second.impact = 0x502, second.from = 1;
    later.impact = 0x503, later.from = 6;
    run({once, other, second, later}, watch = Handler{true});
    CHECK_EQ(game.applied[kOther], 1);
    CHECK_EQ(game.applied[kDoll], 3);

    // Parts of a creature. A weak spot's hit counts for the creature, and for a limb between the two:
    g_parts = {{kWeakSpot, {kLimb, true}}, {kLimb, {kDoll, true}}, {kArmour, {kDoll, false}}};
    for (const bool flagged : {false, true})
        for (const uint32_t next : {kDoll, kLimb}) {
            Attack spot = once, then = once;
            spot.ignore_consecutive = then.ignore_consecutive = flagged;
            spot.target = kWeakSpot, spot.steps = 1;
            then.target = next, then.from = 1, then.steps = 1;
            run({spot, then}, none);
            CHECK_EQ(game.applied[kDoll], 1);
            run({spot, then}, watch = Handler{true});
            CHECK_EQ(game.applied[kDoll], 1);
            CHECK_EQ(watch.events, 1);
        }
    // a piece of armour with health of its own keeps the hit: the blow on the body in the next step is a real one,
    for (const bool flagged : {false, true}) {
        Attack mask = once, body = once;
        mask.ignore_consecutive = body.ignore_consecutive = flagged;
        mask.target = kArmour, mask.steps = 1;
        body.from = 1, body.steps = 1;
        run({mask, body}, none);
        CHECK_EQ(game.applied[kArmour], 1);
        CHECK_EQ(game.applied[kDoll], 1);
        run({mask, body}, watch = Handler{true});
        CHECK_EQ(game.applied[kArmour], 1);
        CHECK_EQ(game.applied[kDoll], 1);
        CHECK_EQ(watch.events, 2);
    }
    // and of two parts hit in one step the game applies the stronger hit only, so the other part is not hit yet.
    {
        Attack mask = once, body = once, again = once;
        mask.target = kArmour, mask.damage = 30, mask.steps = 1;
        body.steps = 1;
        again.from = 1, again.steps = 1;
        run({mask, body, again}, none);
        CHECK_EQ(game.applied[kArmour], 1);
        CHECK_EQ(game.applied[kDoll], 1);
        run({mask, body, again}, watch = Handler{true});
        CHECK_EQ(game.applied[kArmour], 1);
        CHECK_EQ(game.applied[kDoll], 1);
    }
    g_parts.clear();

    // A mod's hit shape (kiln.creatures): its factor counts once, held or not, and the blow still lands once.
    static float factor = 2.0f;
    static KilnHitShapesInternalApi shapes{};
    shapes.header.size = sizeof shapes;
    shapes.lookup_part = [](KilnEntity part, KilnHitShapeHitInfo* out) -> uint8_t {
        out->found = part == kHead;
        out->damage_factor = factor;
        return out->found;
    };
    shapes.any_active = [] { return uint8_t{1}; };
    g_hit_shapes = &shapes;
    g_parts = {{kHead, {kDoll, true}}};
    {
        Attack head = once, body = once;
        head.target = kHead, body.damage = 15;
        run({head}, none);
        CHECK_EQ(game.applied[kDoll], 1);
        CHECK_EQ(game.taken[kDoll], 20);
        run({head}, watch = Handler{true});
        CHECK_EQ(game.applied[kDoll], 1);
        CHECK_EQ(game.taken[kDoll], 20);
        CHECK_EQ(watch.events, 1);
        for (Handler h : {Handler{false}, Handler{true}}) {  // the stronger of the two is the one after the factor
            run({body, head}, h);
            CHECK_EQ(game.applied[kDoll], 1);
            CHECK_EQ(game.taken[kDoll], 20);
        }
        factor = 0;  // a part that takes nothing: still one blow, and a handler can give it an amount
        run({head}, watch = Handler{true});
        CHECK_EQ(game.applied[kDoll], 1);
        CHECK_EQ(game.taken[kDoll], 0);
        CHECK_EQ(watch.events, 1);
        run({head}, change = Handler{true, false, 25});
        CHECK_EQ(game.applied[kDoll], 1);
        CHECK_EQ(game.taken[kDoll], 25);
        CHECK_EQ(change.events, 1);
    }
    g_hit_shapes = nullptr;
    g_parts.clear();

    // God mode with the record's flag (the ordinary swing): offered in each step too.
    g_god.insert(kDoll), g_god_count = 1;
    Attack flagged_once = once;
    flagged_once.ignore_consecutive = true;
    run({flagged_once}, god = Handler{true});
    CHECK_EQ(game.applied[kDoll], 0);
    CHECK_EQ(god.events, 3);
    g_god.clear(), g_god_count = 0;

    // Two blows of different impacts in one step both land, and so do two of them in the step the other is held.
    {
        Attack a = once, b = once;
        b.impact = 0x504;
        run({a, b}, watch = Handler{true});
        CHECK_EQ(game.applied[kDoll], 2);
        CHECK_EQ(watch.events, 2);
    }

    // The answer ends with the hold, and is only for this world's impacts.
    {
        run({once}, watch = Handler{true}, 1);  // held after step 0, no Pre since
        const auto ask = [](void* sys, uint32_t impact, uint32_t entity) {
            gf::combat::alreadyHit::AfterEvent ev{sys, impact, entity, false};
            on_already_hit_after(ev);
            return ev.value;
        };
        CHECK_EQ(ask(&g_world_system, 0x501, kDoll), 1);
        CHECK_EQ(ask(&g_other_system, 0x501, kDoll), 0);
        CHECK_EQ(ask(&g_world_system, 0x502, kDoll), 0);
        CHECK_EQ(ask(&g_world_system, 0x501, kOther), 0);
        CHECK_EQ(ask(&g_world_system, 0x501, 0), 0);
        for (int step = 1; step <= 4; ++step) g_step = step, conclusion();  // no Pre any more: put back unchanged
        CHECK_EQ(ask(&g_world_system, 0x501, kDoll), 0);
        CHECK_EQ(game.applied[kDoll], 1);
    }

    // and attacks with the record's flag (the ordinary swing of a player or a creature) stay one hit: reported once, landed
    // once, changed or canceled like any other. In 0.2.0-dev.33.31 none of them landed while a handler listened.
    for (const bool asks : {true, false}) {
        Attack swing = once;
        swing.ignore_consecutive = true, swing.once = asks;
        run({swing}, none);
        CHECK_EQ(game.applied[kDoll], 1);
        run({swing}, watch = Handler{true});
        CHECK_EQ(game.applied[kDoll], 1);
        CHECK_EQ(game.taken[kDoll], 10);
        CHECK_EQ(watch.events, 1);
        run({swing}, change = Handler{true, false, 25});
        CHECK_EQ(game.applied[kDoll], 1);
        CHECK_EQ(game.taken[kDoll], 25);
        CHECK_EQ(change.events, 1);
        run({swing}, cancel = Handler{true, true});
        CHECK_EQ(game.applied[kDoll], 0);
        CHECK_EQ(cancel.events, 3);
        Attack next = swing;  // the next swing, while the first one's hit is held
        next.impact = 0x505, next.from = 1;
        run({swing, next}, watch = Handler{true});
        CHECK_EQ(game.applied[kDoll], 2);
        CHECK_EQ(watch.events, 2);
    }

    // A hit with the flag after one without it of the same blow, on the same target: the game skips the second, and so does
    // Pre, before the handler hears of it (the first is applied after the second was held).
    {
        Attack plain = once, flagged = once;
        plain.once = flagged.once = false, flagged.ignore_consecutive = true;
        plain.steps = 1, flagged.from = 1, flagged.steps = 1;
        run({plain, flagged}, none);
        CHECK_EQ(game.applied[kDoll], 1);
        run({plain, flagged}, watch = Handler{true});
        CHECK_EQ(game.applied[kDoll], 1);
        CHECK_EQ(watch.events, 1);
    }

    // The handler added or removed in the middle of a swing: one hit, whichever step it is.
    for (const bool asks : {true, false})
        for (int step = 0; step <= 4; ++step) {
            Attack swing = once;
            swing.ignore_consecutive = true, swing.once = asks;
            Handler added{true}, removed{true};
            added.from = step, removed.until = step;
            run({swing}, added);
            CHECK_EQ(game.applied[kDoll], 1);
            CHECK_EQ(added.events, step == 0);
            run({swing}, removed);
            CHECK_EQ(game.applied[kDoll], 1);
            CHECK_EQ(removed.events, step >= 1);
        }

    // Combat.Damage as a game hit: held, reported and put back like one; canceled it ends dropped.
    {
        Request q{7, 0, KILN_DAMAGE_AS_GAME_HIT, false, {}};
        put<uint32_t>(q.rec.b, H.target, kDoll);
        put<uint32_t>(q.rec.b, H.root_target, kDoll);
        put<uint32_t>(q.rec.b, H.impact, kKilnImpactTag | 7);
        put<int32_t>(q.rec.b, H.health_change, -10);
        run({}, watch = Handler{true}, 12, &q);
        CHECK_EQ(game.applied[kDoll], 1);
        CHECK_EQ(watch.events, 1);
        run({}, cancel = Handler{true, true}, 12, &q);
        CHECK_EQ(game.applied[kDoll], 0);
        CHECK_EQ(cancel.events, 1);
        CHECK_EQ(g_req_state[7].st.state, KILN_HIT_DROPPED);
    }

    if (g_fail) return std::printf("repeat hold: %d failed\n", g_fail), 1;
    std::printf("repeat hold: ok\n");
    return 0;
}
