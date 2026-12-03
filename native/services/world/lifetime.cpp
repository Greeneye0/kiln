// SPDX-License-Identifier: MIT
// gate: binder frame (kiln.world: the entity lifetime ledger's two observing detours, record retirement and the entity map's emplace, and their record reads, on the exact qualified server)
// kiln.world's entity lifetime ledger in the game (world.entity_incarnation, dev.33; lifetime_ledger.h has the rules,
// docs/re/entity-lifetime.md the reverse engineering): two observing detours, installed at load and only on an exact
// build sigdb qualifies (qualified/world.entity_incarnation, the dedicated server 27054986 today):
//   - world/EntityRetire, the lower retirement routine (storage, record, reason): the record's incarnation ends before
//     the routine's teardown runs. Every engine destroy path calls it (five direct calls, no other reference);
//   - world/EntityMapEmplace, the entity map's emplace (map, result, &id): the id's incarnation ends before the call,
//     and the record the call leaves under the id gets a new one after it. It is the only insertion into an entity map
//     (CreateEntity's birth and the grid/delta applier's create-or-update: two direct calls).
// Neither detour changes anything the game does: they read the id and the result, then continue. A record or a result
// that cannot be read forgets every incarnation (the invalidation epoch). Publishes kiln.internal.world.lifetime
// (kiln_world_lifetime_internal.h) and the capability row world.entity_incarnation.
#include <windows.h>

#include <atomic>
#include <cstdio>
#include <cstring>
#include <string>

#include "kiln_hook.hpp"
#include "kiln_world_lifetime_internal.h"
#include "lifetime_ledger.h"
#include "services/kiln_caps.h"
#include "world_internal.h"

namespace kw {
namespace {

constexpr char kRow[] = "world.entity_incarnation";
constexpr char kFeature[] = "qualified/world.entity_incarnation";

kiln::RawHook g_retire, g_emplace;
uintptr_t g_map = 0;        // spawn/storage.entity_map: the entity map inside a storage
uintptr_t g_record_id = 0;  // spawn/record.id
uintptr_t g_inserted = 0;   // world/lifetime.emplace_inserted: the "inserted" byte of the emplace's result
std::atomic<bool> g_covering{false};
const char* g_off = "kiln.world's lifetime ledger has not started";  // static strings only
char g_why[160] = "";

KilnStr ks(const char* s) { return KilnStr{s, std::strlen(s)}; }

uintptr_t sym(const char* n) {
    uintptr_t a = 0;
    return g_api->symbol(ks(n), &a) == KILN_OK ? a : 0;
}
int64_t cst(const char* n) {
    int64_t v = -1;
    return g_api->constant(ks(n), &v) == KILN_OK ? v : -1;
}

// The game's (storage, record, reason) teardown of one record. Its return value, if any, passes through.
uintptr_t retire_detour(uintptr_t storage, uintptr_t record, uint8_t reason) {
    uint32_t id = 0;
    if (record && seh_copy(&id, reinterpret_cast<const void*>(record + g_record_id), sizeof id) && id)
        lifetime::ledger().retiring(storage, id, record);
    else
        lifetime::ledger().invalidate("a retired entity record could not be read");
    return g_retire.call<uintptr_t>(storage, record, reason);
}

// The entity map's try-emplace: result {record, inserted} at `out`, returns `out`.
void* emplace_detour(uintptr_t map, void* out, const uint32_t* key) {
    uint32_t id = 0;
    const bool known = key && seh_copy(&id, key, sizeof id);
    const uintptr_t storage = map - g_map;
    if (known) lifetime::ledger().before_insert(storage, id);
    void* const r = g_emplace.call<void*>(map, out, key);
    uint64_t record = 0;
    uint8_t fresh = 0;
    if (known && out && seh_copy(&record, out, sizeof record) &&
        seh_copy(&fresh, static_cast<const uint8_t*>(out) + g_inserted, sizeof fresh))
        lifetime::ledger().inserted(storage, id, static_cast<uintptr_t>(record), fresh != 0);
    else
        lifetime::ledger().invalidate("an entity map emplace could not be read");
    return r;
}

uintptr_t server_storage() {
    const uintptr_t w = g_world.load(std::memory_order_acquire);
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

const KilnWorldLifetimeInternalApi kInternal = {
    {sizeof(KilnWorldLifetimeInternalApi), KILN_WORLD_LIFETIME_INTERNAL_VERSION}, &t_ready, &t_current, &t_same, &t_epoch,
};

}  // namespace

const char* lifetime_refusal() {
    if (!g_covering.load(std::memory_order_acquire)) return g_off;
    if (!lifetime::ledger().active()) {
        const char* r = lifetime::ledger().reason();
        return r && *r ? r : "kiln.world's lifetime ledger stopped";
    }
    return nullptr;
}

KilnResult lifetime_current(KilnEntity entity, uint32_t* incarnation) { return t_current(entity, incarnation); }

void lifetime_init() {
    if (g_api->side() != KILN_SIDE_SERVER) {
        g_off = "the entity lifetime ledger runs on the dedicated server only (a client build is a live-test candidate)";
        return;
    }
    if (!g_api->feature(ks(kFeature))) {
        g_off = "this build has no exact qualification of the entity lifetime points (qualified/world.entity_incarnation)";
        return;
    }
    const uintptr_t retire = sym("world/EntityRetire"), emplace = sym("world/EntityMapEmplace");
    const int64_t map = cst("spawn/storage.entity_map"), id = cst("spawn/record.id"),
                  inserted = cst("world/lifetime.emplace_inserted");
    if (!retire || !emplace || map <= 0 || id < 0 || inserted <= 0) {
        g_off = "the entity lifetime points or their offsets did not resolve on this build";
        return;
    }
    g_map = static_cast<uintptr_t>(map);
    g_record_id = static_cast<uintptr_t>(id);
    g_inserted = static_cast<uintptr_t>(inserted);
    // The ledger runs only with both points observed: one without the other would miss births or retirements.
    if (!g_retire.install(g_api, g_owner, retire, reinterpret_cast<void*>(&retire_detour), "kiln.world lifetime: retire")) {
        std::snprintf(g_why, sizeof g_why, "the retirement observer was not installed: %s", g_retire.error() ? g_retire.error() : "?");
        g_off = g_why;
        return;
    }
    if (!g_emplace.install(g_api, g_owner, emplace, reinterpret_cast<void*>(&emplace_detour), "kiln.world lifetime: emplace")) {
        g_retire.revoke();
        std::snprintf(g_why, sizeof g_why, "the birth observer was not installed: %s", g_emplace.error() ? g_emplace.error() : "?");
        g_off = g_why;
        return;
    }
    // Serials of a ledger made again in this process (kiln.world reloaded) start elsewhere than its predecessor's.
    lifetime::ledger().start(1u + static_cast<uint32_t>(GetTickCount64() % 0x40000000u));
    g_covering.store(true, std::memory_order_release);
    const uintptr_t storage = server_storage();
    KW_I("entity lifetime ledger: covering births (emplace %p) and retirements (%p) from now on%s", reinterpret_cast<void*>(emplace),
         reinterpret_cast<void*>(retire),
         storage ? "; a server world already exists: its entities from before have no incarnation and refuse identity-bound writes" : "");
}

void lifetime_publish() {
    if (g_api->register_service(g_owner, ks(KILN_WORLD_LIFETIME_INTERNAL_SERVICE), &kInternal) != KILN_OK)
        KW_W("kiln.internal.world.lifetime was not published: nonplayer identity in other services stays off");
}

void lifetime_ready() {
    const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(ks(KILN_CAPS_SERVICE), KILN_CAPS_VERSION));
    if (!caps || !caps->report) return;
    const char* refusal = lifetime_refusal();
    caps->report(g_owner, ks(kRow), refusal ? KILN_CAP_UNAVAILABLE : KILN_CAP_AVAILABLE,
                 refusal ? (g_api->feature(ks(kFeature)) ? KILN_CAP_REASON_FAULTED : KILN_CAP_REASON_POLICY) : KILN_CAP_REASON_NONE,
                 ks(refusal ? refusal : "entity incarnations from the engine's emplace and lower retirement routine"));
}

void lifetime_world_stopping() {
    if (!g_covering.load(std::memory_order_acquire)) return;
    const lifetime::Stats s = lifetime::ledger().stats();
    KW_I("entity lifetime ledger: the server world stops after %llu births, %llu rebirths, %llu retirements (%llu of ids "
         "without an incarnation, %llu of other records), %llu unrecorded, %llu invalidations, %llu entries in %llu "
         "storages; last incarnation %u, epoch %u",
         static_cast<unsigned long long>(s.births), static_cast<unsigned long long>(s.rebirths),
         static_cast<unsigned long long>(s.retirements), static_cast<unsigned long long>(s.unknown),
         static_cast<unsigned long long>(s.mismatched), static_cast<unsigned long long>(s.unrecorded),
         static_cast<unsigned long long>(s.invalidations), static_cast<unsigned long long>(s.entries),
         static_cast<unsigned long long>(s.storages), s.last_serial, s.epoch);
    lifetime::ledger().invalidate("the server world stopped");
}

}  // namespace kw
