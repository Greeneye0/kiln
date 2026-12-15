// SPDX-License-Identifier: MIT
// gate: binder creatureState (Summoning Staff decisions before the game's own create, reset or bed assignment)
// Both sites are server programs in the dedicated and hosted images. See docs/re/npc-roster.md.
#include <windows.h>

#include <atomic>
#include "game_functions/items.g.h"
#include "game_functions/quests.g.h"
#include "game_functions/spawn.g.h"
#include "game_functions/world.g.h"
#include "knowledge_internal.h"
#include "summon_staff.h"
#include "summon_staff_core.h"

namespace kiln::survivors::staff {
namespace {
namespace gf = kiln::gate::functions;
namespace spawn = gf::spawn::actorSpawnEntity;
using bed = gf::quests::assignNpc::tap_staffBed;
using knowledge::kstr;

const KilnApi* g_api = nullptr;
const KilnPlayersApi* g_players = nullptr;
KilnOwner g_owner = 0;
Layout g_layout;
bool g_ready = false; uint32_t g_reason = KILN_CAP_REASON_FAULTED;
std::atomic<KilnSurvivorStaffFn> g_dispatch{nullptr};

// As for combat.release, compare the *job's* storage to the server world's. A host has two
// worlds, and an entity id alone says nothing about which one is executing this sequence.
bool player_of(void* ctx, KilnEntity* player) {
    const uintptr_t world = g_api->server_world();
    void* job = nullptr;
    if (!world || !ctx || !knowledge::rd(reinterpret_cast<uintptr_t>(ctx), &job) || !job) return false;
    const auto storage = gf::items::jobStorage::call(g_owner, job);
    if (!storage.ok() || !storage.value) return false;
    const auto address = reinterpret_cast<uintptr_t>(storage.value);
    uint8_t kind = 0;
    if (address > UINTPTR_MAX - static_cast<uintptr_t>(g_layout.kind) || !knowledge::rd(address + static_cast<uintptr_t>(g_layout.kind), &kind) ||
        !authority(g_layout, world, address, kind)) return false;
    KilnEntity id = 0;
    const auto entity = gf::world::currentEntityId::call(g_owner, ctx, &id);
    if (!entity.ok() || !entity.value || !knowledge::rd(reinterpret_cast<uintptr_t>(entity.value), player) || !*player) return false;
    KilnPlayer p{};
    p.size = sizeof p;
    return g_players->get(*player, &p) == KILN_OK && p.entity == *player && p.state == KILN_PLAYER_IN_GAME;
}

bool guarded(const KilnSurvivorStaff& s, bool accepted, KilnSurvivorStaffFn fn) {
    __try {
        return refused(s, accepted, fn);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool dispatch(void* ctx, const void* params, bool accepted) {
    const auto fn = g_dispatch.load(std::memory_order_acquire);
    if (!fn) return false;
    KilnSurvivorStaff s{};
    auto read = [](uintptr_t a, void* dst, size_t n) {
        return knowledge::copy_guarded(dst, reinterpret_cast<const void*>(a), n);
    };
    if (!placement(g_layout, reinterpret_cast<uintptr_t>(params), read, knowledge::catalog_has_summon_tool, &s) ||
        !player_of(ctx, &s.player)) return false;
    return guarded(s, accepted, fn);
}

void before_place(spawn::BeforeEvent& ev) {
    if (!ev.cancelled() && dispatch(ev.actorIter, ev.params, false)) ev.cancel(0);
}

void after_place(spawn::AfterEvent& ev) {
    // The arguments still belong to the caller's stack. Never retain them or assume a matched TLS pair.
    if (!ev.unwinding() && !ev.cancelled() && ev.result()) dispatch(ev.actorIter, ev.params, true);
}

void before_bed(bed::ModifyEvent& ev) {
    const auto fn = g_dispatch.load(std::memory_order_acquire);
    if (!fn || !ev.npcId || !ev.bed) return;
    KilnSurvivorStaff s{sizeof s, 0, ev.npcId, ev.bed, {}};
    if (player_of(ev.programCtx, &s.player) && guarded(s, false, fn)) ev.npcId = 0;
}
}  // namespace

bool ready(const KilnApi* api, KilnOwner owner, const KilnPlayersApi* players, const KilnKnowledgeApi* knowledge) {
    if (g_ready) return true;
    g_api = api; g_players = players; g_owner = owner;
    auto fail = [](uint32_t r) { g_reason = r; return false; };
    if (!api || !api->server_world || !players || !players->get || !knowledge || !knowledge->status) return fail(KILN_CAP_REASON_SERVICE_MISSING);
    if (!api->feature(kstr("survivors.staff")) || !api->feature(kstr("quests.knowledge")) || !api->feature(kstr("quests.npc")) ||
        !spawn::is_resolved() || !bed::is_resolved() || !gf::items::jobStorage::is_resolved() || !gf::world::currentEntityId::is_resolved())
        return fail(KILN_CAP_REASON_SYMBOL_MISSING);
    auto get = [api](const char* key, int64_t& v) { return api->constant(kstr(key), &v) == KILN_OK; };
    if (!get("survivors/staff.guid", g_layout.guid) || !get("survivors/staff.position", g_layout.position) ||
        !get("spawn/actor_params.used_item", g_layout.item) || !get("world.storage", g_layout.world_storage) ||
        !get("storage.kind", g_layout.kind) || !qualified(g_layout)) return fail(KILN_CAP_REASON_SYMBOL_MISSING);
    KilnKnowledgeStatus ks{}; ks.size = sizeof ks;
    if (knowledge->status(&ks) != KILN_OK || !ks.knowledge || !ks.npc) return fail(KILN_CAP_REASON_FAULTED);
    auto before = spawn::before<&before_place>(owner, 0, KILN_GF_SUB_CHECKED, "survivors/StaffPlace");
    if (!before) return fail(KILN_CAP_REASON_FAULTED);
    auto after = spawn::after<&after_place>(owner, 0, KILN_GF_SUB_CHECKED, "survivors/StaffAccepted");
    if (!after) return fail(KILN_CAP_REASON_FAULTED);
    auto assign = bed::modify<&before_bed>(owner, 0, KILN_GF_SUB_CHECKED, "survivors/StaffBed");
    if (!assign) return fail(KILN_CAP_REASON_FAULTED);
    (void)before.detach();
    (void)after.detach();
    (void)assign.detach();
    g_reason = KILN_CAP_REASON_NONE; g_ready = true;
    return true;
}

uint32_t reason() { return g_reason; }

KilnResult KILN_CALL set_dispatcher(KilnSurvivorStaffFn fn) {
    if (!g_api || !g_ready) return KILN_ERR_UNAVAILABLE;
    if (!g_api->on_tick_thread || !g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    g_dispatch.store(fn, std::memory_order_release);
    return KILN_OK;
}
}  // namespace kiln::survivors::staff
