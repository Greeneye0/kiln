// SPDX-License-Identifier: MIT
// gate: binder frame (kiln.world: the entity lifetime ledger's paired lifetime observers, record retirement and the entity map's emplace, and their record reads, on a qualified build)
// kiln.world's entity lifetime ledger in the game (world.entity_incarnation, dev.33; lifetime_ledger.h has the rules,
// docs/re/entity-lifetime.md the reverse engineering): paired lifetime observers, installed at load and only on an exact
// build sigdb qualifies (qualified/world.entity_incarnation, server and, on request, client storage):
//   - world/EntityRetire, the lower retirement routine (storage, record, reason): the record's incarnation ends before
//     the routine's teardown runs. Every engine destroy path calls it (five direct calls, no other reference);
//   - world/EntityMapEmplace, the entity map's emplace (map, result, &id): the id's incarnation ends before the call,
//     and the record the call leaves under the id gets a new one after it. It is the only insertion into an entity map
//     (CreateEntity's birth and the grid/delta applier's create-or-update: two direct calls).
// And, for what a retirement was (lifetime_retired.h), spawn/DestroyEntity is observed: the call that retires an entity,
// its mode, and whether the game's per-frame step (SimStep) made it. World objects' retirements are copied into a
// bounded buffer that kiln.internal.world.lifetime's retired() hands to readers on the tick.
// No observer changes anything the game does: they read the id and the result, then continue. A record or a result
// that cannot be read forgets every incarnation (the invalidation epoch). Publishes kiln.internal.world.lifetime
// (kiln_world_lifetime_internal.h) and the capability row world.entity_incarnation.
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cstdio>
#include <cstring>
#include <iterator>
#include <mutex>
#include <unordered_set>
#include <string>

#include "entity_changes.h"
#include "game_functions/core.g.h"
#include "game_functions/spawn.g.h"
#include "game_functions/world.g.h"
#include "kiln_call_site.hpp"
#include "kiln_world_lifetime_internal.h"
#include "lifetime_ledger.h"
#include "lifetime_retired.h"
#include "services/kiln_caps.h"
#include "world_internal.h"
#include "../owner_retire.h"

namespace kw {
namespace {

constexpr char kRow[] = "world.entity_incarnation";
constexpr char kFeature[] = "qualified/world.entity_incarnation";

namespace retire = kiln::gate::functions::world::entityRetire;
namespace emplace = kiln::gate::functions::world::entityMapEmplace;
namespace destroy = kiln::gate::functions::spawn::destroyEntity;
static_assert(lifetime::RetiredRing::kCapacity == KILN_WORLD_RETIREMENT_KEPT);
static_assert(static_cast<uint32_t>(lifetime::Cause::Unknown) == KILN_WORLD_RETIREMENT_UNKNOWN &&
              static_cast<uint32_t>(lifetime::Cause::Destroyed) == KILN_WORLD_RETIREMENT_DESTROYED &&
              static_cast<uint32_t>(lifetime::Cause::Unloaded) == KILN_WORLD_RETIREMENT_UNLOADED);
// BEFORE runs high to low, AFTER low to high. Observe the arguments after
// other subscribers have edited them and the result before any postprocessing.
// The core keeps Kiln's own INT32_MIN subscriptions innermost, below a tied
// mod's or external owner's registered later (kiln_gate_functions.h).
constexpr int32_t kEngineBoundary = INT32_MIN;
uintptr_t g_map = 0;        // spawn/storage.entity_map: the entity map inside a storage
uintptr_t g_record_id = 0;  // spawn/record.id
uintptr_t g_inserted = 0;   // world/lifetime.emplace_inserted: the "inserted" byte of the emplace's result
std::atomic<bool> g_covering{false};
// An independent sequence, stack and epoch. A client world can stop while its host is saving.
// Leave the table unallocated until a mod asks. No new hooks or scans.
std::atomic<bool> g_client_tracking{false};
std::mutex g_client_mu;
std::unordered_set<KilnOwner> g_client_readers;
lifetime::Ledger& client_ledger() {
    static auto* const ledger = new lifetime::Ledger;
    return *ledger;
}

std::atomic<bool> g_observer_failed{false};
std::atomic<bool> g_reported_live{false};
const char* g_off = "kiln.world's lifetime ledger has not started";  // static strings only
lifetime::RetiredRing g_retired;
uintptr_t g_sim_step = 0;  // SimStep's entry; 0: its mode-1 destroys stay unknown
std::atomic<bool> g_destroys_observed{false};
std::atomic<bool> g_destroys_lost{false};  // said on the tick, not in the observer's callback

KilnStr ks(const char* s) { return KilnStr{s, std::strlen(s)}; }

int64_t cst(const char* n) {
    int64_t v = -1;
    return g_api->constant(ks(n), &v) == KILN_OK ? v : -1;
}

// The server world's: its ledger and the change log read from the same observers.
void invalidate_all(const char* why) {
    lifetime::ledger().invalidate(why);
    entity_changes::log().invalidate();
}

void invalidate_side(bool client, const char* why) { client ? client_ledger().invalidate(why) : invalidate_all(why); }

void unknown_storage(const char* why) {
    invalidate_all(why);
    if (g_client_tracking.load(std::memory_order_acquire)) client_ledger().invalidate(why);
}

void suspend_all(const char* why) {
    lifetime::ledger().suspend(why);
    entity_changes::log().stop();
}

void observer_disabled(KilnHandle) {
    // Neither births nor retirements alone can establish identity after a fault.
    g_observer_failed.store(true, std::memory_order_release);
    suspend_all("an entity lifetime observer stopped");
}

// Both hooks also run on the host's client and prediction workers. Birth can precede
// the first tick, so use the engine's storage kind even before server_world() is published.
bool storage_kind(uintptr_t storage, uint8_t* kind) {
    if (storage && seh_copy(kind, reinterpret_cast<const void*>(storage + L.storage_kind), sizeof *kind)) return true;
    unknown_storage("an entity storage kind could not be read");
    return false;
}

// The DestroyEntity calls on this thread. A retirement inside one is that call's doing.
thread_local lifetime::DestroyFrames t_destroys;

void before_destroy(const destroy::BeforeEvent& event) {
    const bool step = event.flag1 == 1 && g_sim_step && kiln::function_start(event.caller()) == g_sim_step;
    t_destroys.enter({reinterpret_cast<uintptr_t>(event.storage), event.entity, event.flag1, step});
}
void after_destroy(const destroy::AfterEvent&) { t_destroys.leave(); }

void destroy_observer_disabled(KilnHandle) {
    g_destroys_observed.store(false, std::memory_order_release);
    g_destroys_lost.store(true, std::memory_order_release);
}

void before_retire(const retire::BeforeEvent& event) {
    if (!g_covering.load(std::memory_order_acquire)) return;
    const auto storage = reinterpret_cast<uintptr_t>(event.storage);
    uint8_t kind{};
    if (!storage_kind(storage, &kind)) return g_retired.push_lost();
    if (kind != KILN_WORLD_SERVER && (kind != KILN_WORLD_CLIENT || !g_client_tracking.load(std::memory_order_acquire))) return;
    uint32_t id = 0;
    const auto record = reinterpret_cast<uintptr_t>(event.record);
    if (!record || !seh_copy(&id, reinterpret_cast<const void*>(record + g_record_id), sizeof id) || !id) {
        if (kind == KILN_WORLD_CLIENT) return client_ledger().invalidate("a client retirement could not be read");
        invalidate_all("a retired entity record could not be read");
        return g_retired.push_lost();
    }
    if (kind == KILN_WORLD_CLIENT) return client_ledger().retiring(storage, id, record);
    lifetime::ledger().retiring(storage, id, record);
    entity_changes::log().record(id, KILN_WORLD_CHANGE_RETIRED);
    if (!(id & lifetime::kWorldObjectBit)) return;
    const auto* call = g_destroys_observed.load(std::memory_order_acquire) ? t_destroys.retiring(storage, id) : nullptr;
    g_retired.push(id, lifetime::classify(event.reason, call), event.reason);
}

// Keep the key that was invalidated on entry. A new value at the key address
// on return must never enroll a different entity. Pair even on engine unwind.
struct Insertion {
    uintptr_t storage;
    uint32_t id;
    void* out;
    uint32_t epoch;
    unsigned level;
};
thread_local Insertion pending[8];
thread_local Insertion client_pending[8];
thread_local unsigned client_tracked = 0;
thread_local unsigned depth = 0, tracked = 0;

void before_emplace(const emplace::BeforeEvent& event) {
    if (!g_covering.load(std::memory_order_acquire)) return;
    // Pair every call, but reserve the bounded stack for server insertions.
    ++depth;
    const auto map = reinterpret_cast<uintptr_t>(event.map);
    if (map <= g_map) {
        unknown_storage("an entity map could not be identified");
        return;
    }
    const auto storage = map - g_map;
    uint8_t kind{};
    if (!storage_kind(storage, &kind)) return;
    const bool client = kind == KILN_WORLD_CLIENT;
    if (kind != KILN_WORLD_SERVER && (!client || !g_client_tracking.load(std::memory_order_acquire))) return;
    auto& ledger = client ? client_ledger() : lifetime::ledger();
    auto& n = client ? client_tracked : tracked;
    auto& stack = client ? client_pending : pending;
    if (n >= std::size(stack)) {
        const char* const why = "entity map insertion nesting exceeded the tracking limit";  // kept by the ledger: static
        client ? ledger.suspend(why) : suspend_all(why);
        return;
    }
    auto& entry = stack[n++];
    entry = {storage, 0, event.out, ledger.epoch(), depth};
    if (!event.key || !seh_copy(&entry.id, event.key, sizeof entry.id) || !entry.id) {
        entry.out = nullptr;
        invalidate_side(client, "an entity map or its key could not be identified");
        return;
    }
    ledger.before_insert(entry.storage, entry.id);
}

void after_emplace(const emplace::AfterEvent& event) {
    if (!depth) {
        unknown_storage("unpaired entity map insertion");
        return;
    }
    const unsigned level = depth--;
    const bool client = client_tracked && client_pending[client_tracked - 1].level == level;
    if (!client && (!tracked || pending[tracked - 1].level != level)) return;
    const auto entry = client ? client_pending[--client_tracked] : pending[--tracked];
    if (client && !g_client_tracking.load(std::memory_order_acquire)) return;
    auto& ledger = client ? client_ledger() : lifetime::ledger();
    if (entry.epoch != ledger.epoch()) return;
    uintptr_t record = 0;
    uint32_t id = 0;
    uint8_t fresh = 0;
    if (event.unwinding() || event.cancelled() || !entry.out || event.result() != entry.out ||
        event.out != entry.out || reinterpret_cast<uintptr_t>(event.map) - g_map != entry.storage ||
        !event.key || !seh_copy(&id, event.key, sizeof id) || id != entry.id ||
        !seh_copy(&record, entry.out, sizeof record) ||
        !seh_copy(&fresh, static_cast<const uint8_t*>(entry.out) + g_inserted, sizeof fresh) || fresh > 1) {
        invalidate_side(client, "an entity map emplace could not be confirmed");
        return;
    }
    ledger.inserted(entry.storage, entry.id, record, fresh != 0, entry.epoch);
    if (!client && record != 0) entity_changes::log().record(entry.id, KILN_WORLD_CHANGE_BORN);
}

uintptr_t server_storage() {
    const uintptr_t w = g_api->server_world();
    return w && L.world_storage > 0 ? storage_of(w) : 0;
}

// ---- kiln.internal.world.lifetime ----
KilnResult KILN_CALL t_ready(char* why, size_t cap) {
    const char* reason = lifetime_refusal();
    if (!reason) return KILN_OK;
    if (why && cap) std::snprintf(why, cap, "%s", reason);
    return KILN_ERR_UNAVAILABLE;
}
KilnResult KILN_CALL t_current(KilnEntity entity, uint32_t* incarnation) {
    if (!incarnation) return KILN_ERR_INVALID_ARGUMENT;
    *incarnation = lifetime::kNone;
    if (!g_covering.load(std::memory_order_acquire)) return KILN_ERR_UNAVAILABLE;
    const uintptr_t storage = server_storage();
    if (!storage) return KILN_ERR_UNAVAILABLE;
    switch (lifetime::ledger().lookup(storage, entity, 0, incarnation)) {
        case lifetime::Answer::Enrolled: return KILN_OK;
        case lifetime::Answer::Unenrolled: return KILN_ERR_NOT_FOUND;
        case lifetime::Answer::Busy: return KILN_ECS_ERR_BUSY;  // no answer now, not "another entity": ask again
        default: return KILN_ERR_UNAVAILABLE;
    }
}
int32_t KILN_CALL t_same(KilnEntity entity, uint32_t incarnation) {
    uint32_t now = lifetime::kNone;
    return incarnation != lifetime::kNone && t_current(entity, &now) == KILN_OK && now == incarnation ? 1 : 0;
}
uint32_t KILN_CALL t_epoch() { return g_covering.load(std::memory_order_acquire) ? lifetime::ledger().epoch() : 0; }
KilnResult KILN_CALL t_retired(KilnWorldRetirementCursor* cursor, KilnWorldRetirement* out, uint32_t cap, uint32_t* count,
                               uint32_t* missed) {
    if (!cursor || !count || !missed || (cap && !out)) return KILN_ERR_INVALID_ARGUMENT;
    *count = *missed = 0;
    if (lifetime_refusal()) return KILN_ERR_UNAVAILABLE;
    lifetime::RetiredCursor at{cursor->instance, cursor->next};
    lifetime::Retirement batch[64];
    do {
        uint32_t n = 0, lost = 0;
        g_retired.read(at, batch, std::min<uint32_t>(cap - *count, static_cast<uint32_t>(std::size(batch))), &n, &lost);
        *missed += std::min(lost, UINT32_MAX - *missed);
        for (uint32_t i = 0; i < n; ++i)
            out[(*count)++] = {batch[i].entity, static_cast<uint8_t>(batch[i].cause), batch[i].reason, 0};
        if (!n) break;
    } while (*count < cap);
    cursor->instance = at.instance;
    cursor->next = at.next;
    return KILN_OK;
}

const KilnWorldLifetimeInternalApi kInternal = {
    {sizeof(KilnWorldLifetimeInternalApi), KILN_WORLD_LIFETIME_INTERNAL_VERSION}, &t_ready, &t_current, &t_same, &t_epoch,
    &t_retired,
};

// Without DestroyEntity's calls no retirement is known to be a destroy: unloads still are, and the rest stays unknown.
void observe_destroys() {
    g_sim_step = kiln::gate::functions::core::simStep::address();
    if (destroy::is_resolved()) {
        auto entering = destroy::before(g_owner, &before_destroy, kEngineBoundary, KILN_GF_SUB_CHECKED,
                                        "spawn/DestroyEntity", &destroy_observer_disabled);
        auto leaving = destroy::after(g_owner, &after_destroy, kEngineBoundary, KILN_GF_SUB_CHECKED,
                                      "spawn/DestroyEntity", &destroy_observer_disabled);
        if (entering && leaving) {
            (void)entering.detach();
            (void)leaving.detach();
            g_destroys_observed.store(true, std::memory_order_release);
        }
    }
    if (!g_destroys_observed.load(std::memory_order_acquire))
        KW_W("entity lifetime ledger: DestroyEntity could not be observed: a world object the game destroys is found by "
             "Kiln.Saves' two-minute rule, not at once");
    else if (!g_sim_step)
        KW_W("entity lifetime ledger: SimStep did not resolve: a world object the per-frame step destroys is found by "
             "Kiln.Saves' two-minute rule, not at once");
}

// ---- kiln.internal.world.changes ----
int32_t KILN_CALL c_read(uint64_t* epoch, uint64_t* cursor, KilnWorldEntityChange* out, uint32_t capacity,
                         uint32_t* out_count) {
    if (!g_covering.load(std::memory_order_acquire) || !lifetime::ledger().active()) {
        if (epoch) *epoch = 0;
        if (cursor) *cursor = 0;
        if (out_count) *out_count = 0;
        return KILN_WORLD_CHANGES_INACTIVE;
    }
    return entity_changes::log().read(epoch, cursor, out, capacity, out_count);
}

const KilnWorldChangesInternalApi kChangesInternal = {
    {sizeof(KilnWorldChangesInternalApi), KILN_WORLD_CHANGES_INTERNAL_VERSION}, &c_read,
};

}  // namespace

bool lifetime_suspended() {
    return g_covering.load(std::memory_order_acquire) && !lifetime::ledger().active();
}

const char* lifetime_refusal() {
    if (!g_covering.load(std::memory_order_acquire)) return g_off;
    if (!lifetime::ledger().active()) {
        const char* r = lifetime::ledger().reason();
        return r && *r ? r : "kiln.world's lifetime ledger stopped";
    }
    return nullptr;
}

KilnResult lifetime_current(KilnEntity entity, uint32_t* incarnation) { return t_current(entity, incarnation); }

uint32_t KILN_CALL t_client_incarnation(KilnOwner owner, KilnEntity entity) {
    if (!owner || lifetime_refusal() || !g_api->session || g_api->side() != KILN_SIDE_CLIENT) return 0;
    auto& ledger = client_ledger();
    {
        std::lock_guard lock(g_client_mu);
        if (kiln::retire::gone(owner)) return 0;
        if (g_client_readers.insert(owner).second && g_client_readers.size() == 1) {
            ledger.start(1);
            g_client_tracking.store(true, std::memory_order_release);
        }
    }
    KilnSessionInfo s{};
    s.size = sizeof s;
    if (!entity || g_api->session(&s) != KILN_OK || !s.worlds[KILN_WORLD_CLIENT]) return 0;
    uint32_t value = 0;
    const auto storage = storage_of(s.worlds[KILN_WORLD_CLIENT]);
    return ledger.lookup(storage, entity, 0, &value) == lifetime::Answer::Enrolled ? value : 0;
}

void client_lifetime_retire(KilnOwner owner) {
    kiln::retire::mark(owner);
    std::lock_guard lock(g_client_mu);
    if (g_client_readers.erase(owner) && g_client_readers.empty()) {
        g_client_tracking.store(false, std::memory_order_release);
        client_ledger().invalidate("the last client reader unloaded");
    }
}

void lifetime_init(bool world_events) {
    if (!world_events || !g_api->feature(ks("world.lifecycle"))) {
        g_off = "the entity lifetime ledger requires server world stop notifications";
        return;
    }
    if (!g_api->feature(ks(kFeature))) {
        g_off = "this build has no exact qualification of the entity lifetime points (qualified/world.entity_incarnation)";
        return;
    }
    const int64_t map = cst("spawn/storage.entity_map"), id = cst("spawn/record.id"),
                  inserted = cst("world/lifetime.emplace_inserted");
    if (!retire::is_resolved() || !emplace::is_resolved() || L.storage_kind < 0 || L.world_storage <= 0 ||
        map <= 0 || id < 0 || inserted <= 0) {
        g_off = "the entity lifetime points or their offsets did not resolve on this build";
        return;
    }
    g_map = static_cast<uintptr_t>(map);
    g_record_id = static_cast<uintptr_t>(id);
    g_inserted = static_cast<uintptr_t>(inserted);
    // The ledger runs only with both points observed: one without the other would miss births or retirements.
    auto retirement = retire::before(g_owner, &before_retire, kEngineBoundary, KILN_GF_SUB_CHECKED, "world/EntityRetire", &observer_disabled);
    auto opening = emplace::before(g_owner, &before_emplace, kEngineBoundary, KILN_GF_SUB_CHECKED, "world/EntityMapEmplace", &observer_disabled);
    auto closing = emplace::after(g_owner, &after_emplace, kEngineBoundary, KILN_GF_SUB_CHECKED, "world/EntityMapEmplace", &observer_disabled);
    if (!retirement || !opening || !closing) {
        g_off = "the entity retirement and insertion observers could not all be installed";
        KW_W("entity lifetime ledger: off until the next start: %s (the hooks lines above say why). In a world that runs here "
             "(a server's, single player, a hosted game), mods can't fly creatures or drive them on the ground, so mounts don't "
             "work, and creatures' attack speed stays the game's. Joining a server isn't affected. To get it back, start %s again",
             g_off, g_api->side() == KILN_SIDE_CLIENT ? "the game" : "the server");
        return;  // the scoped subscriptions roll back together
    }
    (void)retirement.detach();
    (void)opening.detach();
    (void)closing.detach();
    g_retired.start(GetTickCount64() + 1);
    observe_destroys();
    // A reloaded service starts its serials elsewhere than its predecessor.
    lifetime::ledger().start(1u + static_cast<uint32_t>(GetTickCount64() % 0x40000000u));
    entity_changes::log().start();
    // A hook can be disabled between registration and start(). Never let start()
    // reactivate a ledger that already lost an observer during that window.
    if (g_observer_failed.load(std::memory_order_acquire))
        suspend_all("an entity lifetime observer stopped");
    g_covering.store(true, std::memory_order_release);
    const uintptr_t storage = server_storage();
    KW_I("entity lifetime ledger: covering births (emplace %p) and retirements (%p) from now on%s", reinterpret_cast<void*>(emplace::address()),
         reinterpret_cast<void*>(retire::address()),
         storage ? "; a server world already exists: its entities from before have no incarnation and refuse identity-bound writes" : "");
}

void lifetime_publish() {
    if (g_api->register_service(g_owner, ks(KILN_WORLD_LIFETIME_INTERNAL_SERVICE), &kInternal) != KILN_OK)
        KW_W("kiln.internal.world.lifetime was not published: nonplayer identity in other services stays off");
    if (g_api->register_service(g_owner, ks(KILN_WORLD_CHANGES_INTERNAL_SERVICE), &kChangesInternal) != KILN_OK)
        KW_W("kiln.internal.world.changes was not published: incremental entity change discovery stays off");
}

void lifetime_ready() {
    const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(ks(KILN_CAPS_SERVICE), KILN_CAPS_VERSION));
    if (!caps || !caps->report) return;
    const char* refusal = lifetime_refusal();
    const auto reason = !refusal ? KILN_CAP_REASON_NONE :
        g_api->feature(ks(kFeature)) ? KILN_CAP_REASON_FAULTED : KILN_CAP_REASON_POLICY;
    if (caps->report(g_owner, ks(kRow), refusal ? KILN_CAP_UNAVAILABLE : KILN_CAP_AVAILABLE, reason,
                     ks(refusal ? refusal : "entity incarnations from the engine's emplace and lower retirement routine")) != KILN_OK)
        return;
    g_reported_live.store(!refusal);
    if (!refusal || !lifetime_suspended() || !caps->find) return;
    // A lost observer is permanent. Capability dependencies do not propagate at
    // runtime, so add a world-owned refusal alongside existing consumer reports.
    // Leave absent services and already held rows alone.
    for (const char* name : {"world.rider_teleport", "queries.placement_exclusions", "anim.nonplayer_identity",
                             "creature_control.ground", "creature_control.ground.jump"}) {
        KilnCapRow row{};
        row.size = sizeof row;
        if (caps->find(ks(name), &row) == KILN_OK && row.state != KILN_CAP_UNAVAILABLE)
            caps->report(g_owner, ks(name), KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, ks(refusal));
    }
}

void lifetime_pre() {
    // Report a permanent suspension from a drained server boundary. Reporting can
    // notify mods synchronously, so it cannot run in an engine observer or under the ledger lock.
    if (g_reported_live.load(std::memory_order_relaxed) && lifetime_suspended()) lifetime_ready();
    if (g_destroys_lost.exchange(false, std::memory_order_acq_rel))
        KW_W("entity lifetime ledger: the DestroyEntity observer stopped: from now on a world object the game destroys is "
             "found by Kiln.Saves' two-minute rule, not at once");
}

void lifetime_world_stopping(const KilnWorldEvent& event) {
    if (!g_covering.load(std::memory_order_acquire)) return;
    if (event.kind == KILN_WORLD_SERVER) lifetime_pre();
    auto& ledger = lifetime::ledger();
    // A hosting client's server, client and prediction storage may stop independently.
    // An unidentifiable storage is the only case that needs a global invalidation.
    if (!event.world || L.world_storage <= 0 || event.world > UINTPTR_MAX - static_cast<uintptr_t>(L.world_storage))
        return unknown_storage("the stopping world's storage could not be identified");
    if (event.kind == KILN_WORLD_CLIENT && g_client_tracking.load(std::memory_order_acquire))
        client_ledger().invalidate("the client world stopped"); // late emplace returns cannot enroll after this
    if (event.kind != KILN_WORLD_SERVER) return ledger.storage_stopped(storage_of(event.world));
    entity_changes::log().invalidate();
    const lifetime::Stats s = lifetime::ledger().stats();
    KW_I("entity lifetime ledger: the server world stops after %llu births, %llu rebirths, %llu retirements (%llu of ids "
         "without an incarnation, %llu of other records), %llu unrecorded, %llu invalidations, %llu entries in %llu "
         "storages; last incarnation %u, epoch %u",
         static_cast<unsigned long long>(s.births), static_cast<unsigned long long>(s.rebirths),
         static_cast<unsigned long long>(s.retirements), static_cast<unsigned long long>(s.unknown),
         static_cast<unsigned long long>(s.mismatched), static_cast<unsigned long long>(s.unrecorded),
         static_cast<unsigned long long>(s.invalidations), static_cast<unsigned long long>(s.entries),
         static_cast<unsigned long long>(s.storages), s.last_serial, s.epoch);
    ledger.storage_stopped(storage_of(event.world), true);
}

}  // namespace kw
