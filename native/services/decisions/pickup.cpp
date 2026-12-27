// SPDX-License-Identifier: MIT
// gate: binder event (kiln.decisions: event:Decision answers through the Gate's event writer; the producers' hooks are the binder's)
// kiln.decisions, the walk-over pickup producer (kind 2): the entry hook at events/PickupInRange (the helper the
// game's walk-over program loot_pickup_in_range calls), the exposure samples at both window calls, the discovery of
// drops and receivers, and ReevaluatePickup. The rules are in pickup_core.h; this file gives them the game. The
// interaction helper (events/PickupToInventory) is not touched: interaction loot is LootEvent's.
//
// events.pickup is on since 0.2.0-dev.29 (nothing ships held) and not yet confirmed in a real game (guided check
// 07-events.decision-rollback). The core's gate list has no entry for it; should the owner ever hold the row again,
// kiln_caps_held keeps the hook out.
//
// Engine facts (chapter 07 §2): Result8* pickup(Result8* out, ProgramContext* ctx, const PickupSlice* source, ...);
// out, ctx, source in RCX, RDX, R8. The rest is per build (pickup_core.h DropLayout, from sigdb captures and the build's
// reflection): server 26430253 / client 26430625 take (other, singletons, senders, u32 receiver, u8 feedback) after
// source, receiver at entry [RSP+0x38], feedback [RSP+0x40], the drop's PickupItem at source+8 (item +0, raw amount u16
// +0x1a); server 27054986 takes the program's template slot first (R9), receiver [RSP+0x40], feedback [RSP+0x48], the
// drop's DynamicRuntimePickupItem at source+8 (item +0, amount +6) and the template's RuntimePickupItem from *R9 when the
// drop's item id is 0. Result8 is {uint8 error; pad[3]; uint32 zero} on both: a refusal writes those 8 bytes, never 12.
// CHUNKED on a dedicated server (the world thread), but nothing here assumes it. A hosting client's client and
// prediction worlds run the range program too: a visit whose context (RDX) is not the server world's passes untouched.
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cstring>
#include <string>

#include "../world/kiln_world_changes_internal.h"
#include "game_functions/decisions.g.h"
#include "game_functions/world.g.h"
#include "host.h"
#include "pickup_core.h"
#include "pickup_discover.h"
#include "producer_arm.h"
#include "services/kiln_players.h"

namespace kiln::decisions::pickup_producer {
namespace {

namespace gf = kiln::gate::functions;
using PickupEntryEv = gf::decisions::pickupInRange::tap_entry::ModifyEvent;

constexpr uint8_t kNothingAdded = 0x15;     // the helper's own "nothing added" result
constexpr uint32_t kRangeReceiver = 4;      // DynamicIsPlayerInRange (16 bytes): receiver +4 (the caller reads it there)

pickup::DropLayout g_drop;  // the helper's contract on this build (ready())
uint32_t g_zone_hash = 0, g_range_hash = 0, g_item_hash = 0, g_tpl_hash = 0;
const KilnPlayersApi* g_players = nullptr;
const KilnWorldChangesInternalApi* g_changes = nullptr;

pickup::Exposures g_exposures;
pickup::Discovery g_discovery;  // world thread only
ProducerArm g_arm;  // Ready at the start, Armed once a mod listens for a walk-over pickup
std::atomic<uint32_t> g_logged{0};
std::atomic<uint64_t> g_off_world{0};

KilnStr ks(const char* s) { return KilnStr{s, std::strlen(s)}; }

struct HookPorts {
    PickupEntryEv& ev;
    uint32_t e = UINT32_MAX;

    bool armed() const { return g_arm.armed() && host::holding_allowed(); }
    bool server_world() const { return host::in_server_world(ev.ctx); }  // RDX: the context
    uint32_t receiver() const { return pickup::entry_receiver(g_drop, reinterpret_cast<uintptr_t>(ev.stackPtr)); }
    bool any_interest() const { return host::interest_state(KILN_DECISION_WALKOVER) != 0; }
    uint32_t entity() {
        if (e == UINT32_MAX) {
            uint32_t out = 0;
            const auto res = gf::world::currentEntityId::call(host::owner(), ev.ctx, &out);
            if (res.status == KILN_GF_ERR_FAULTED) {
                host::hook_faulted("the walk-over pickup hook (CurrentEntityId)", 0);
                e = 0;
            } else {
                e = (res.ok() && res.value) ? *static_cast<uint32_t*>(res.value) : 0;
            }
        }
        return e;
    }
    bool interested(uint32_t entity) const { return host::interested(KILN_DECISION_WALKOVER, entity); }
    // R8: the source slice; R9: the template slot where the build's helper falls back to it
    bool item(uint32_t* item, uint32_t* amount) const {
        return pickup::hook_item(g_drop, reinterpret_cast<uintptr_t>(ev.source), reinterpret_cast<uintptr_t>(ev.templateSlot), item, amount);
    }
    uint32_t feedback() const { return pickup::entry_feedback(g_drop, reinterpret_cast<uintptr_t>(ev.stackPtr)); }
    uint64_t epoch() const { return host::epoch(); }
    uint64_t step() const { return host::step(); }
    bool holding() const { return host::holding(); }
    bool row(uint32_t entity, uint64_t epoch, Row* out) const {
        const auto t = host::table();
        if (t->world_epoch != epoch) return false;
        const Row* found = t->find(entity);
        if (!found) return false;
        *out = *found;
        return true;
    }
};

void pickup_body(void* ctx) {
    auto& ev = *static_cast<PickupEntryEv*>(ctx);
    HookPorts p{ev};
    const uint64_t filed = g_exposures.stats.filed.load(std::memory_order_relaxed);
    if (g_exposures.visit(p, host::broker()) != pickup::Visit::Refuse) return;
    // The helper's own ordinary "nothing added": 8 bytes, the rest of the caller's buffer untouched; return to the
    // caller with out in RAX, as the helper does.
    auto* out = static_cast<uint8_t*>(ev.resultOut);
    std::memset(out, 0, 8);
    out[0] = kNothingAdded;
    ev.returnVal = ev.resultOut;
    ev.trampolineRsp = ev.stackPtr;
    if (g_exposures.stats.filed.load(std::memory_order_relaxed) != filed) {
        const unsigned long tid = GetCurrentThreadId();
        const bool worker = tid != host::world_thread();
        if (worker) g_off_world.fetch_add(1, std::memory_order_relaxed);
        g_logged.fetch_add(1, std::memory_order_relaxed);
    }
}

void pickup_mid(PickupEntryEv& ev) {
    unsigned long code = 0;
    // A fault before the refusal's last three writes leaves the registers as they were: the helper runs (Pass).
    if (!seh::call(&pickup_body, &ev, &code)) host::hook_faulted("the walk-over pickup hook", code);
}

// The window samples: the drop's DynamicIsPlayerInRange and its item (the build's per-entity pickup component, and the
// template's where the helper falls back to it), read where no world job is live.
struct SamplePorts {
    bool read(uint32_t drop, uint32_t* receiver, uint32_t* item, uint32_t* amount) const {
        const KilnWorldApi* w = host::world();
        uint32_t size = 0;
        const auto* range = static_cast<const uint8_t*>(w->component(drop, g_range_hash, &size));
        if (!range || size < kRangeReceiver + 4) return false;
        *receiver = *reinterpret_cast<const uint32_t*>(range + kRangeReceiver);
        const auto* rec = static_cast<const uint8_t*>(w->component(drop, g_item_hash, &size));
        // kiln.world's read, not the game's own: that one can hand out a pointer that leads nowhere (docs/re/world.md
        // "Template values")
        auto tpl = [w, drop](uint32_t* n) -> const uint8_t* {
            *n = 0;
            if (w->header.size < offsetof(KilnWorldApi, template_component) + sizeof(void*) || !w->template_component) return nullptr;
            return static_cast<const uint8_t*>(w->template_component(drop, g_tpl_hash, n));
        };
        return pickup::sample_item(g_drop, rec, size, tpl, item, amount);
    }
    bool same_life(const KilnEventEntityKey& key) const {
        Row row;
        return host::resolve(key.entity, &row) && row.key.life_serial == key.life_serial;
    }
    bool interested(uint32_t entity) const { return host::interested(KILN_DECISION_WALKOVER, entity); }
};

void not_in(const char* why, uint32_t reason, int level) {
    g_arm.refuse(why, reason);
    host::logf(level, "decisions: walk-over pickups are not held: %s", why);
}

}  // namespace

void ready() {
    const KilnApi* api = host::api();
    if (!gf::bound()) gf::bind_from(api);
    if (kiln_caps_held(host::caps(), ks("events.pickup")))  // a hold the owner put on the row (none since 0.2.0-dev.29)
        return not_in("events.pickup is held by the core's gate list (\"preview\" in kiln.json lifts it)", KILN_CAP_REASON_POLICY,
                      KILN_LOG_INFO);
    if (!api->feature(ks("events.pickup"))) return not_in("feature events.pickup did not resolve on this game build", KILN_CAP_REASON_SYMBOL_MISSING, KILN_LOG_WARN);
    // the helper's contract on this build: its arguments and item loads (sigdb) and the drop's components (reflection)
    pickup::DropCaptures c;
    auto cst = [api](const char* name, int64_t* out) { return api->constant(ks(name), out) == KILN_OK; };
    if (!cst("events/pickup.receiver_arg", &c.receiver_arg) || !cst("events/pickup.feedback_arg", &c.feedback_arg) ||
        !cst("events/pickup.source_item", &c.source_item) || !cst("events/pickup.item_amount", &c.item_amount))
        return not_in("a constant of the walk-over helper's arguments did not resolve (events/pickup.*)", KILN_CAP_REASON_SYMBOL_MISSING, KILN_LOG_WARN);
    if (std::string layout_why; !pickup::drop_layout(kiln::game_enum::types(api), c, &g_drop, &layout_why))
        return not_in(layout_why.c_str(), KILN_CAP_REASON_SYMBOL_MISSING, KILN_LOG_WARN);
    if (g_drop.template_fallback && (!gf::world::getTemplateComponent::is_resolved() || !api->feature(ks("world.template_values"))))
        return not_in("GetTemplateComponent or world.template_values did not resolve: the samples could not read a drop's template item "
                      "where this build's helper falls back to it", KILN_CAP_REASON_SYMBOL_MISSING, KILN_LOG_WARN);
    if (!host::world_layout_known())
        return not_in("the world layout constants world.storage, storage.kind and items/storage.next_id did not resolve: the hook could not tell the server world "
                      "from a hosting client's client and prediction worlds",
                      KILN_CAP_REASON_SYMBOL_MISSING, KILN_LOG_WARN);
    if (!gf::decisions::pickupInRange::tap_entry::is_resolved() || !gf::world::currentEntityId::is_resolved())
        return not_in("a symbol of the pickup hook did not resolve (events/PickupInRange, world/CurrentEntityId)", KILN_CAP_REASON_SYMBOL_MISSING,
                      KILN_LOG_WARN);
    const KilnWorldApi* world = host::world();
    g_zone_hash = world->component_hash(ks("PickupItemZone"));
    g_range_hash = world->component_hash(ks("DynamicIsPlayerInRange"));
    g_item_hash = world->component_hash(ks(g_drop.component.c_str()));
    g_tpl_hash = g_drop.template_fallback ? world->component_hash(ks(g_drop.template_component.c_str())) : 0;
    g_players = static_cast<const KilnPlayersApi*>(api->service(ks(KILN_PLAYERS_SERVICE), KILN_PLAYERS_VERSION));
    const auto* changes = static_cast<const KilnWorldChangesInternalApi*>(
        api->service(ks(KILN_WORLD_CHANGES_INTERNAL_SERVICE), KILN_WORLD_CHANGES_INTERNAL_VERSION));
    g_changes = (changes && changes->header.size >= sizeof(KilnWorldChangesInternalApi) && changes->read) ? changes : nullptr;
    g_arm.ready();
    host::hook_kind(KILN_DECISION_WALKOVER);
    host::logf(KILN_LOG_INFO, "decisions: walk-over pickups can be held; the entry hook at events/PickupInRange goes in when a mod listens "
               "for one, nothing is hooked before (receiver [rsp+0x%x], feedback [rsp+0x%x], item %s at source+%u: id +%u, amount +%u%s)",
               g_drop.receiver_at, g_drop.feedback_at, g_drop.component.c_str(), g_drop.source_item, g_drop.item_id, g_drop.amount,
               g_drop.template_fallback ? ", the template's RuntimePickupItem when its id is 0" : "");
}

bool arm() {
    auto preparation = g_arm.preparing();
    if (g_arm.armed()) return true;
    const bool ok = g_arm.prepare(host::install_safe(), [](std::string& error) {
        auto sub = gf::decisions::pickupInRange::tap_entry::modify(
            host::owner(), &pickup_mid, 100, KILN_GF_SUB_CHECKED, "kiln.decisions/walk-over-pickup");
        if (sub) {
            sub.detach();
            return true;
        }
        error = "the pickup hook could not be installed (status " + std::to_string(sub.status()) + ")";
        return false;
    });
    if (g_arm.pending()) { host::pending("events.pickup"); return true; }
    static std::atomic<bool> told{false};
    if (told.exchange(true)) return ok;
    if (ok) {
        host::available("events.pickup");
        host::logf(KILN_LOG_INFO, "decisions: walk-over pickups are held from now on (entry hook at events/PickupInRange; the interaction helper "
                   "is untouched)");
    } else if (g_arm.state() == ProducerArm::State::Refused && g_arm.reason() == KILN_CAP_REASON_FAULTED) {
        const std::string why = g_arm.why();
        host::logf(KILN_LOG_WARN, "decisions: walk-over pickups are not held: %s", why.c_str());
        host::hook_kind_off(KILN_DECISION_WALKOVER);
        host::lower("events.pickup", KILN_CAP_REASON_FAULTED, why.c_str());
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
bool busy() { return g_exposures.size() != 0; }
bool try_clear() {
    g_discovery.reset();
    return g_exposures.try_clear();
}
void clear() {
    g_discovery.reset();
    g_exposures.clear();
}
void reset_discovery() { g_discovery.reset(); }

void discover(uint64_t epoch, uint64_t step, std::vector<uint32_t>& wanted,
              std::vector<StaticHint>& static_hints, std::vector<uint32_t>& reborn_ids) {
    if (!g_arm.armed() || host::interest_state(KILN_DECISION_WALKOVER) == 0) return;
    // Drops: every entity with PickupItemZone (tracked incrementally via kiln.internal.world.changes when active, else
    // refreshed on (entity_count, next_id) changes). Receivers: the live players; a spawned character as receiver is
    // named by the interest itself (decisions.cpp adds those ids).
    const KilnWorldApi* world = host::world();
    static std::vector<pickup::PlayerLocation> player_locs;  // world thread only
    player_locs.clear();
    bool all_players_located = (g_players && g_players->list);
    if (g_players && g_players->list) {
        KilnPlayer players[32];
        uint32_t n = 0;
        for (auto& pl : players) pl.size = sizeof pl;
        if (g_players->list(0, players, 32, &n) == KILN_OK || n > 0) {
            if (n > 32) all_players_located = false;
            for (uint32_t i = 0; i < std::min<uint32_t>(n, 32); ++i) {
                if (players[i].state != KILN_PLAYER_IN_GAME || !players[i].entity) continue;
                wanted.push_back(players[i].entity);
                if (players[i].flags & KILN_PLAYER_HAS_POSITION) {
                    player_locs.push_back({players[i].position.x, players[i].position.y, players[i].position.z});
                } else {
                    KilnVec3 pos{};
                    if (world->position(players[i].entity, &pos) == KILN_OK)
                        player_locs.push_back({pos.x, pos.y, pos.z});
                    else
                        all_players_located = false;
                }
            }
        }
    }

    const bool any_exposures = g_exposures.size() != 0;
    struct LivePorts {
        const KilnWorldApi* world;
        bool any_exposures;
        int32_t read_changes(uint64_t* ep, uint64_t* cur, KilnWorldEntityChange* out, uint32_t cap, uint32_t* n) const {
            if (!g_changes || !g_changes->read) {
                if (n) *n = 0;
                return KILN_WORLD_CHANGES_INACTIVE;
            }
            return g_changes->read(ep, cur, out, cap, n);
        }
        KilnResult find_zones(KilnEntity* out, uint32_t cap, uint32_t* count) const {
            return world->find(g_zone_hash, out, cap, count);
        }
        bool has_zone(uint32_t entity) const {
            uint32_t sz = 0;
            return world->component(entity, g_zone_hash, &sz) != nullptr;
        }
        bool position(uint32_t entity, double pos[3]) const {
            KilnVec3 p{};
            if (world->position(entity, &p) != KILN_OK) return false;
            pos[0] = p.x;
            pos[1] = p.y;
            pos[2] = p.z;
            return true;
        }
        bool world_counters(uint32_t* ec, uint32_t* nid) const {
            if (!world || world->header.size < offsetof(KilnWorldApi, entity_count) + sizeof(void*) || !world->entity_count)
                return false;
            uint32_t n = 0;
            if (!host::entity_counter(&n)) return false;
            *ec = world->entity_count();
            *nid = n;
            return true;
        }
        uint64_t exposure_misses() const { return g_exposures.stats.misses.load(std::memory_order_relaxed); }
        bool has_exposure(uint32_t entity) const { return any_exposures && g_exposures.has_exposure(entity); }
    };
    LivePorts ports{world, any_exposures};
    const auto current = host::table();
    g_discovery.update(epoch, step, *current, player_locs, all_players_located, ports, wanted, static_hints, reborn_ids);
}

void window_begin(uint64_t epoch, uint64_t step) {
    if (!g_arm.armed()) return;
    SamplePorts s;
    g_exposures.sample(epoch, step, host::broker(), s, true);
}

void window_end(uint64_t epoch, uint64_t step) {
    if (!g_arm.armed()) return;
    SamplePorts s;
    g_exposures.sample(epoch, step, host::broker(), s, false);
}

void world_stopped() {
    g_discovery.reset();
    if (!g_exposures.try_clear()) return;  // a fault left its lock held (the service is shut down): nothing more here
    const auto& s = g_exposures.stats;
    if (g_arm.armed())
        host::logf(KILN_LOG_INFO,
                   "decisions: walk-over pickups this world: filed %llu (%llu on a worker thread), refused visits %llu, permitted %llu, released %llu, "
                   "exposures closed %llu, reopened %llu, permits expired %llu, metadata misses %llu, dropped %llu, other worlds' visits passed %llu",
                   static_cast<unsigned long long>(s.filed.load()), static_cast<unsigned long long>(g_off_world.load()),
                   static_cast<unsigned long long>(s.refused.load()), static_cast<unsigned long long>(s.permitted.load()),
                   static_cast<unsigned long long>(s.released.load()), static_cast<unsigned long long>(s.closed.load()),
                   static_cast<unsigned long long>(s.reopened.load()), static_cast<unsigned long long>(s.expired.load()),
                   static_cast<unsigned long long>(s.misses.load()),
                   static_cast<unsigned long long>(s.dropped.load()), static_cast<unsigned long long>(s.foreign.load()));
}

KilnResult reevaluate(uint32_t drop, uint32_t receiver, uint32_t* reset) {
    if (reset) *reset = 0;
    if (!g_arm.armed()) return KILN_OK;  // nobody listened yet: no exposure was held, nothing to reopen
    const uint32_t n = g_exposures.reopen(drop, receiver, host::broker());
    if (reset) *reset = n;
    return KILN_OK;
}

}  // namespace kiln::decisions::pickup_producer
