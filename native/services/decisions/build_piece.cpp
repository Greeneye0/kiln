// SPDX-License-Identifier: MIT
// gate: binder event (kiln.decisions: event:Decision answers through the Gate's event writer; the producers' hooks are the binder's)
// kiln.decisions, the build-piece producer (kind 32): the observe taps at the head of the event loops of the game's two
// placement programs (events/BuildBlockHead in player_building_blueprints, events/BuildPropHead in
// player_building_place_prop), the attempt's facts read there, and the answer. The rules are in build_core.h; this file
// gives them the game. Terrain edits and dismantling are not touched: those programs and their events are not hooked.
//
// events.build.pieces is a sigdb feature (sigdb/symbols/server.d/decisions-build.json): the loop heads, their locals
// and the cursor transform selector, checked on every supported build by tools/sigport/tests/test_decisions_build.py.
// It does not resolve on server 26430253 / client 26430625 (another loop shape): the row says so there. Not yet
// confirmed in a real game (lab scenario in the v1-build-cancel report).
//
// Engine facts (docs/re, the test above): both programs take the ProgramContext in RCX and keep it in R15 for the whole
// function; RBP is their frame base. At the head the loop's event array is a small vector of event pointers at
// [RBP+data] {data, count, capacity}; the row iterator's slots below RBP hold the player's ServerCursor and the cursor
// transform selector's actor and input; RSI holds the block program's material ItemInfo (null: none). An event's first
// u32 is its type; its mode byte is at event + *(i32*)(event + 4) + 0x64. A placement event is a stable address in the
// player's action sequence resource (DESIGN §2): held, it stays valid until it is handed back or dropped. The
// programs run on the world thread or a worker: the hook reads only these, the published metadata table, and calls the
// selector (a leaf that copies 0x38 bytes of the actor's or input's transform); it never calls managed code.
// A hosting client runs these programs in its client and prediction worlds too: a visit whose context is not the
// server world's passes before anything is read.
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cstring>
#include <string>

#include "build_core.h"
#include "game_functions/decisions.g.h"
#include "game_functions/world.g.h"
#include "host.h"
#include "producer_arm.h"
#include "services/kiln_players.h"

namespace kiln::decisions::build_producer {
namespace {

namespace gf = kiln::gate::functions;
using BlockHeadEv = gf::decisions::buildBlockLoop::tap_head::Event;
using PropHeadEv = gf::decisions::buildPropLoop::tap_head::Event;

// kiln-game-value: not a game value: Kiln's own buffer, room to spare above the keen::WorldTransform (kTransformBytes) the selector writes
constexpr size_t kTransformOut = 0x100;  // the selector writes 0x38 bytes at its out pointer; the programs pass a larger local

build::Layout g_layout;  // the loops' locals on this build (ready())
const KilnPlayersApi* g_players = nullptr;
build::Holds g_holds;
ProducerArm g_arm;  // Ready at the start, Armed once a mod listens for a player's piece placement
std::atomic<uint64_t> g_off_world{0};  // attempts filed off the world thread (a worker running the program)

KilnStr ks(const char* s) { return KilnStr{s, std::strlen(s)}; }

// One visit of a loop head: what the tap gave.
struct Visit {
    uintptr_t frame;
    const void* material;  // the block program's RSI; null for the prop program
    void* ctx;             // R15: the ProgramContext
    uint32_t program;      // build::kEditBlock, build::kEditProp
};

template <class T>
T at(uintptr_t base, int32_t offset) {
    T v;
    std::memcpy(&v, reinterpret_cast<const void*>(base + static_cast<intptr_t>(offset)), sizeof v);
    return v;
}

struct HookPorts {
    const Visit& v;
    uint32_t e = UINT32_MAX;

    const build::Program& L() const { return g_layout.of(v.program); }
    bool armed() const { return g_arm.armed() && host::holding_allowed(); }
    bool server_world() const { return host::in_server_world(v.ctx); }
    bool any_interest() const { return host::interest_state(KILN_DECISION_BUILD_PIECE) != 0; }
    uint32_t player() {
        if (e == UINT32_MAX) {
            uint32_t out = 0;
            const auto res = gf::world::currentEntityId::call(host::owner(), v.ctx, &out);
            if (res.status == KILN_GF_ERR_FAULTED) {
                host::hook_faulted("the piece placement hook (CurrentEntityId)", 0);
                e = 0;
            } else {
                e = (res.ok() && res.value) ? *static_cast<uint32_t*>(res.value) : 0;
            }
        }
        return e;
    }
    build::Window window() const {
        build::Window w;
        w.data = at<uintptr_t*>(v.frame, L().data);
        w.count = reinterpret_cast<uint64_t*>(v.frame + static_cast<intptr_t>(L().count));
        w.capacity = at<uint64_t>(v.frame, L().capacity);
        return w;
    }
    uint64_t epoch() const { return host::epoch(); }
    uint64_t step() const { return host::step(); }
    bool is_place(uintptr_t event) const { return build::is_attempt(g_layout, v.program, reinterpret_cast<const uint8_t*>(event)); }
    // The piece (the cursor's building item, as the loop looks it up), the block program's material, and the cursor
    // transform through the program's own selector with the program's own arguments.
    build::Facts facts() const {
        build::Facts f;
        f.edit_kind = v.program;
        const auto* cursor = at<const uint8_t*>(v.frame, L().cursor);
        const void* actor = at<const void*>(v.frame, L().actor);
        const void* input = at<const void*>(v.frame, L().input);
        if (!cursor || !actor || !input) {
            f.known = false;
            return f;
        }
        std::memcpy(&f.item, cursor + g_layout.cursor_item, sizeof f.item);
        if (v.material) std::memcpy(&f.material, static_cast<const uint8_t*>(v.material) + g_layout.material_item, sizeof f.material);
        alignas(16) uint8_t out[kTransformOut] = {};
        const auto res = gf::decisions::buildCursorTransform::call(host::owner(), out, actor, input);
        if (res.status == KILN_GF_ERR_FAULTED) host::hook_faulted("the piece placement hook (the cursor transform)", 0);
        if (!res.ok() || !res.value) {
            f.known = false;
            return f;
        }
        std::memcpy(f.transform, res.value, build::kTransformBytes);
        return f;
    }
    // The published table (any thread): the player is there and is still the life that was held.
    bool same_life(const KilnEventEntityKey& key) const {
        const auto t = host::table();
        if (t->world_epoch != host::epoch()) return false;
        const Row* found = t->find(key.entity);
        return found && found->key.life_serial == key.life_serial;
    }
    bool interested(uint32_t player) const { return host::interested(KILN_DECISION_BUILD_PIECE, player); }
    bool holding() const { return host::holding(); }
    bool row(uint32_t player, uint64_t epoch, Row* out) const {
        const auto t = host::table();
        if (t->world_epoch != epoch) return false;
        const Row* found = t->find(player);
        if (!found) return false;
        *out = *found;
        return true;
    }
};

void visit_body(void* ctx) {
    const Visit& v = *static_cast<const Visit*>(ctx);
    HookPorts p{v};
    const uint64_t filed = g_holds.stats.filed.load(std::memory_order_relaxed);
    g_holds.visit(p, host::broker(), v.program);
    if (g_holds.stats.filed.load(std::memory_order_relaxed) != filed && GetCurrentThreadId() != host::world_thread())
        g_off_world.fetch_add(1, std::memory_order_relaxed);
}

void head(const Visit& v, const char* what) {
    unsigned long code = 0;
    // A fault before the array is written back leaves it as the game made it: the program runs its events (Pass).
    if (!seh::call(&visit_body, const_cast<Visit*>(&v), &code)) host::hook_faulted(what, code);
}

void block_head(const BlockHeadEv& ev) {
    if (!g_arm.armed()) return;
    head(Visit{reinterpret_cast<uintptr_t>(ev.frameBase), ev.material, ev.programCtx, build::kEditBlock}, "the block placement hook");
}

void prop_head(const PropHeadEv& ev) {
    if (!g_arm.armed()) return;
    head(Visit{reinterpret_cast<uintptr_t>(ev.frameBase), nullptr, ev.programCtx, build::kEditProp}, "the prop placement hook");
}

// ---- the answer (Pre, tick thread, inside the broker's answer) ----
struct FinishPorts {
    bool same_life(const KilnEventEntityKey& key) const {
        Row row;
        return host::resolve(key.entity, &row) && row.key.life_serial == key.life_serial;
    }
};

uint32_t finish(Finish& f, void*) {
    FinishPorts p;
    return build::finish(f, p);
}

// ---- window_begin (world thread, no world job live) ----
struct KeepPorts {
    bool covers(uint32_t player) const { return host::interested(KILN_DECISION_BUILD_PIECE, player); }
    bool same_life(const KilnEventEntityKey& key) const {
        Row row;
        return host::resolve(key.entity, &row, false) && row.key.life_serial == key.life_serial;
    }
};

void not_in(const char* why, uint32_t reason, int level) {
    g_arm.refuse(why, reason);
    host::logf(level, "decisions: player piece placements are not held: %s", why);
}

}  // namespace

void ready() {
    const KilnApi* api = host::api();
    if (!gf::bound()) gf::bind_from(api);
    if (kiln_caps_held(host::caps(), ks("events.build.pieces")))  // a hold the owner put on the row
        return not_in("events.build.pieces is held by the core's gate list (\"preview\" in kiln.json lifts it)", KILN_CAP_REASON_POLICY,
                      KILN_LOG_INFO);
    if (!api->feature(ks("events.build.pieces")))
        return not_in("feature events.build.pieces did not resolve on this game build (its placement loops are not the ones Kiln reads)",
                      KILN_CAP_REASON_SYMBOL_MISSING, KILN_LOG_WARN);
    build::Captures c;
    auto cst = [api](const char* name, int64_t* out) { return api->constant(ks(name), out) == KILN_OK; };
    cst("events/build.block.data", &c.block_data);
    cst("events/build.block.count", &c.block_count);
    cst("events/build.block.capacity", &c.block_capacity);
    cst("events/build.block.event", &c.block_event);
    cst("events/build.block.cursor_slot", &c.block_cursor);
    cst("events/build.block.actor_slot", &c.block_actor);
    cst("events/build.block.input_slot", &c.block_input);
    cst("events/build.prop.data", &c.prop_data);
    cst("events/build.prop.count", &c.prop_count);
    cst("events/build.prop.capacity", &c.prop_capacity);
    cst("events/build.prop.event", &c.prop_event);
    cst("events/build.prop.cursor_slot", &c.prop_cursor);
    cst("events/build.prop.actor_slot", &c.prop_actor);
    cst("events/build.prop.input_slot", &c.prop_input);
    cst("events/build.prop.place_mode", &c.prop_place_mode);
    cst("events/build.cursor_item", &c.cursor_item);
    cst("events/build.mode_field", &c.mode_field);
    cst("events/build.mode_at", &c.mode_at);
    if (std::string why; !build::layout_of(kiln::game_enum::types(api), c, &g_layout, &why))
        return not_in(why.c_str(), KILN_CAP_REASON_SYMBOL_MISSING, KILN_LOG_WARN);
    if (!host::world_layout_known())
        return not_in("the world layout constants world.storage, storage.kind and items/storage.next_id did not resolve: the hook could not tell the server world "
                      "from a hosting client's client and prediction worlds",
                      KILN_CAP_REASON_SYMBOL_MISSING, KILN_LOG_WARN);
    if (!gf::decisions::buildBlockLoop::tap_head::is_resolved() || !gf::decisions::buildPropLoop::tap_head::is_resolved() ||
        !gf::decisions::buildCursorTransform::is_resolved() || !gf::world::currentEntityId::is_resolved())
        return not_in("a symbol of the placement hooks did not resolve (events/BuildBlockHead, events/BuildPropHead, events/BuildCursorTransform, "
                      "world/CurrentEntityId)",
                      KILN_CAP_REASON_SYMBOL_MISSING, KILN_LOG_WARN);
    g_players = static_cast<const KilnPlayersApi*>(api->service(ks(KILN_PLAYERS_SERVICE), KILN_PLAYERS_VERSION));
    host::broker().set_finisher(KILN_DECISION_BUILD_PIECE, &finish, nullptr);
    g_arm.ready();
    host::hook_kind(KILN_DECISION_BUILD_PIECE);
    host::logf(KILN_LOG_INFO, "decisions: player piece placements can be held; the taps at events/BuildBlockHead and events/BuildPropHead go in "
               "when a mod listens for one, nothing is hooked before (arrays at rbp+0x%x / rbp+0x%x, events 0x%08x / 0x%08x, prop place mode %u)",
               static_cast<unsigned>(g_layout.block.data), static_cast<unsigned>(g_layout.prop.data), g_layout.block.event, g_layout.prop.event,
               static_cast<unsigned>(g_layout.prop.place_mode));
}

bool arm() {
    auto preparation = g_arm.preparing();
    if (g_arm.armed()) return true;
    const bool ok = g_arm.prepare(host::install_safe(), [](std::string& error) {
        // both loops or neither: a subscription that is not detached goes again when it leaves this scope
        auto block = gf::decisions::buildBlockLoop::tap_head::observe(host::owner(), &block_head, 100, KILN_GF_SUB_CHECKED,
                                                                      "kiln.decisions/build-block");
        if (!block) {
            error = "the block placement tap could not be installed (status " + std::to_string(block.status()) + ")";
            return false;
        }
        auto prop = gf::decisions::buildPropLoop::tap_head::observe(host::owner(), &prop_head, 100, KILN_GF_SUB_CHECKED,
                                                                    "kiln.decisions/build-prop");
        if (!prop) {
            error = "the prop placement tap could not be installed (status " + std::to_string(prop.status()) + ")";
            return false;
        }
        block.detach();
        prop.detach();
        return true;
    });
    if (g_arm.pending()) { host::pending("events.build.pieces"); return true; }
    static std::atomic<bool> told{false};
    if (told.exchange(true)) return ok;
    if (ok) {
        host::available("events.build.pieces");
        host::logf(KILN_LOG_INFO, "decisions: player piece placements are held from now on (taps at events/BuildBlockHead and "
                   "events/BuildPropHead; terrain and dismantling are untouched)");
    } else if (g_arm.state() == ProducerArm::State::Refused && g_arm.reason() == KILN_CAP_REASON_FAULTED) {
        const std::string why = g_arm.why();
        host::logf(KILN_LOG_WARN, "decisions: player piece placements are not held: %s", why.c_str());
        host::hook_kind_off(KILN_DECISION_BUILD_PIECE);
        host::lower("events.build.pieces", KILN_CAP_REASON_FAULTED, why.c_str());
    } else {
        told.store(false);  // refused at the start: its row already says why
    }
    return ok;
}

bool pending() { return g_arm.pending(); }
bool installed() { return g_arm.armed(); }
bool usable() { return g_arm.usable(); }
std::string why_not() { return g_arm.why(); }
uint32_t why_not_reason() { return g_arm.reason(); }
bool busy() { return g_holds.size() != 0; }
bool try_clear() { return g_holds.try_clear(); }
void clear() { g_holds.clear(); }

void discover(std::vector<uint32_t>& wanted) {
    // the live players while anyone listens or an attempt is held: the hook asks the table for their lives (a list
    // interest names its players itself)
    if (!g_arm.armed() || (host::interest_state(KILN_DECISION_BUILD_PIECE) == 0 && g_holds.size() == 0)) return;
    if (!g_players || !g_players->list) return;
    KilnPlayer players[32];
    uint32_t n = 0;
    for (auto& pl : players) pl.size = sizeof pl;
    if (g_players->list(0, players, 32, &n) == KILN_OK || n > 0)
        for (uint32_t i = 0; i < std::min<uint32_t>(n, 32); ++i)
            if (players[i].state == KILN_PLAYER_IN_GAME && players[i].entity) wanted.push_back(players[i].entity);
}

void window_begin(uint64_t epoch, uint64_t step) {
    if (!g_arm.armed() || g_holds.size() == 0) return;
    KeepPorts c;
    g_holds.housekeeping(epoch, step, host::broker(), c);
}

void world_stopped() {
    if (!g_holds.try_clear()) return;  // a fault left its lock held (the service is shut down): nothing more here
    const auto& s = g_holds.stats;
    if (g_arm.armed())
        host::logf(KILN_LOG_INFO,
                   "decisions: piece placements since this process started: held %llu (%llu off the world thread), queued %llu, handed back %llu; "
                   "dropped: canceled %llu, ended %llu, changed %llu, other life %llu, not taken back %llu; passed: queue full %llu, "
                   "unread %llu, no metadata %llu, decision queue full %llu, other worlds %llu, locks busy %llu",
                   static_cast<unsigned long long>(s.filed.load()), static_cast<unsigned long long>(g_off_world.load()),
                   static_cast<unsigned long long>(s.queued.load()), static_cast<unsigned long long>(s.handed.load()),
                   static_cast<unsigned long long>(s.prevented.load()), static_cast<unsigned long long>(s.ended.load()),
                   static_cast<unsigned long long>(s.changed.load()), static_cast<unsigned long long>(s.stale.load()),
                   static_cast<unsigned long long>(s.expired.load()), static_cast<unsigned long long>(s.overflow.load()),
                   static_cast<unsigned long long>(s.unread.load()), static_cast<unsigned long long>(s.misses.load()),
                   static_cast<unsigned long long>(s.dropped.load()), static_cast<unsigned long long>(s.foreign.load()),
                   static_cast<unsigned long long>(s.lock_bypasses.load()));
}

}  // namespace kiln::decisions::build_producer
