// SPDX-License-Identifier: MIT
// Explicit fixture DLL for a disposable server. Never staged by a release.
#include <cmath>
#include <cstdio>
#include <cstring>
#include <string_view>

#include "../../../core/src/entity_stamp.h"
#include "services/kiln_combat.h"
#include "services/kiln_labbot.h"
#include "services/kiln_world.h"
#include "../rider_fall_internal.h"

namespace {
const KilnApi* api;
KilnOwner owner;
kiln::entitystamp::Source players;
KilnHandle hold;
KilnEntity child;
const KilnRiderFallApi* fall;
const KilnWorldApi* world;
const KilnCombatApi* combat;
int stage;
uint64_t deadline;
uint64_t hit;
int32_t before;
KilnVec3 floor;
constexpr std::string_view name = "Rider Fall Fixture";

void log(const char* message) {
    api->log(owner, KILN_LOG_INFO, {message, std::strlen(message)});
}
void fail(const char* message) {
    if (hold) fall->release(hold);
    hold = 0;
    stage = 4;
    char line[200];
    std::snprintf(line, sizeof line, "rider-fall-lab FAIL: %s", message);
    log(line);
}

template <class T>
const T* service(std::string_view id, uint32_t version) {
    const auto* p = static_cast<const T*>(api->service({id.data(), id.size()}, version));
    return p && p->header.size >= sizeof(T) ? p : nullptr;
}

bool ready_bot(KilnEntity* entity, KilnVec3* at) {
    const auto* bots = service<KilnLabBotApi>(KILN_LABBOT_SERVICE, KILN_LABBOT_VERSION);
    KilnLabBotStatus status{sizeof(KilnLabBotStatus)};
    if (!bots || bots->status(&status) != KILN_OK || !status.available) return false;
    KilnLabBotInfo entries[KILN_LABBOT_MAX]{};
    uint32_t count = 0;
    for (auto& item : entries) item.size = sizeof item;
    if (bots->list(entries, KILN_LABBOT_MAX, &count) != KILN_OK) return false;
    for (uint32_t i = 0; i < count && i < KILN_LABBOT_MAX; ++i) {
        if (entries[i].phase != KILN_LABBOT_IN_GAME || entries[i].name != name ||
            world->position(entries[i].entity, at) != KILN_OK) continue;
        // The driver explicitly stages on the measured 25 m fall column.
        if (std::abs(at->x - 3845.25) > 0.4 || std::abs(at->z - 1479.75) > 0.4 || std::abs(at->y - 766.53) > 1)
            continue;
        *entity = entries[i].entity;
        return true;
    }
    return false;
}

void KILN_CALL run(const KilnTickInfo* tick, void*) {
    if (stage == 4) return;
    if (stage == 0) {
        world = service<KilnWorldApi>(KILN_WORLD_SERVICE, 4);
        combat = service<KilnCombatApi>(KILN_COMBAT_SERVICE, KILN_COMBAT_VERSION);
        fall = service<KilnRiderFallApi>(KILN_RIDER_FALL_SERVICE, KILN_RIDER_FALL_VERSION);
        if (!world || !combat || !fall || !ready_bot(&child, &floor)) return;
        const auto epoch = world->game_world_session(KILN_WORLD_SERVER);
        KilnObjectRef ref{sizeof(KilnObjectRef)};
        uint64_t session = 0;
        if (world->entity_open(owner, owner, KILN_WORLD_SERVER, epoch, child, &ref) != KILN_OK ||
            !players.now(child, kiln::entitystamp::kPlayers, &session)) return fail("no current bot identity");
        KilnHandle wrong = 0;
        if (fall->begin(epoch, child, ref.generation + 1, session, &wrong) == KILN_OK || wrong ||
            fall->begin(epoch, child, ref.generation, session + 1, &wrong) == KILN_OK || wrong)
            return fail("stale child accepted");
        const auto granted = fall->begin(epoch, child, ref.generation, session, &hold);
        if (granted != KILN_OK || !hold || !fall->valid(hold)) {
            char details[100];
            std::snprintf(details, sizeof details, "guard acquire=%d generation=%u epoch=%llu",
                          granted, ref.generation, static_cast<unsigned long long>(epoch));
            return fail(details);
        }
        KilnHealth hp{sizeof(KilnHealth)};
        if (combat->health(child, &hp) != KILN_OK || hp.current <= 10) return fail("bot not mortal and healthy");
        before = hp.current;
        log("rider-fall-lab PASS: core hold acquired; stale generation and player session refused");
        deadline = tick->step + 120;
        stage = 1;
        return;
    }
    if (tick->step > deadline) return fail("step deadline expired");
    KilnHealth hp{sizeof(KilnHealth)};
    if (combat->health(child, &hp) != KILN_OK) return fail("lost bot HP");
    if (stage == 1) {
        uint32_t size = 0;
        constexpr std::string_view fall_name = "DynamicFallDamage";
        const auto* record = static_cast<const float*>(world->component(child, world->component_hash({fall_name.data(), fall_name.size()}), &size));
        if (!record || size != 16 || !fall->valid(hold) ||
            !fall->suppress(child, world->server_world(), record + 3, tick->step) ||
            fall->suppress(child, world->server_world(), record + 3, tick->step + 1) ||
            fall->suppress(child, world->server_world(), record + 2, tick->step))
            return fail("runtime suppression predicate did not pin the current record/current step");
        log("rider-fall-lab PASS: only the exact active fall record and step match protection");
        KilnDamageRequest request{};
        request.size = sizeof request;
        request.target = child;
        request.amount = 7;
        if (combat->damage(owner, &request, &hit) != KILN_OK || !hit) return fail("ordinary hit was refused");
        stage = 2;
        return;
    }
    if (stage == 2 && hp.current < before) {
        if (!fall->valid(hold)) return fail("ordinary damage removed protection");
        log("rider-fall-lab PASS: ordinary damage reduced HP while protection was active");
        if (fall->release(hold) != KILN_OK || fall->valid(hold) || fall->release(hold) != KILN_OK)
            return fail("release was not immediate and idempotent");
        hold = 0;
        KilnTeleportRequest request{};
        request.size = sizeof request;
        request.entity = child;
        request.target = floor;
        request.target.y += 25.5;
        uint64_t teleport = 0;
        if (world->teleport(owner, &request, &teleport) != KILN_OK || !teleport) return fail("drop teleport refused");
        stage = 3;
        deadline = tick->step + 360;
        return;
    }
    if (stage == 3 && hp.current == 0) {
        log("rider-fall-lab PASS: ordinary drop killed the mortal bot after release");
        log("rider-fall-lab done: PASS");
        stage = 4;
    }
}
}

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* host, KilnOwner id, KilnPluginInfo* info) {
    if (host->side() != KILN_SIDE_SERVER) return KILN_ERR_UNAVAILABLE;
    api = host;
    owner = id;
    players.init(api);
    info->id = {"kiln.rider-fall-lab", 19};
    info->version = {"1", 1};
    KilnHandle sub = 0;
    return api->subscribe_tick(owner, KILN_TICK_POST, &run, nullptr, &sub);
}
