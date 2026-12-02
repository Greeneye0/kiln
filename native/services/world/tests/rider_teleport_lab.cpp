// SPDX-License-Identifier: MIT
// Disposable exact-build fixture. Exercises the stock consume guard in isolation with explicit
// test decisions for the surrounding geometry and realm proof.
#include "../rider_recovery_teleport.h"
#include "../../../core/src/entity_stamp.h"
#include "services/kiln_labbot.h"

#include <atomic>
#include <cmath>
#include <cstdio>
#include <string_view>

namespace {
const KilnApi* api;
KilnOwner owner;
const KilnWorldApi* world;
const RiderRecoveryTeleportApi* guard;
kiln::entitystamp::Source players;
KilnAttachmentKey rider{};
KilnVec3 origin{};
int64_t pad_target[3]{};
uint64_t outstanding;
uint64_t deadline;
unsigned scenario = 0;
bool complete = false;
std::atomic<unsigned> before{0}, worker{0};
constexpr std::string_view kBot = "Guarded Teleport Fixture";

void log(std::string_view line) { api->log(owner, KILN_LOG_INFO, {line.data(), line.size()}); }

template<class T>
const T* lookup(std::string_view name, uint32_t version) {
    const auto* p = static_cast<const T*>(api->service({name.data(), name.size()}, version));
    return p && p->header.size >= sizeof(T) ? p : nullptr;
}

bool find_rider() {
    const auto* bots = lookup<KilnLabBotApi>(KILN_LABBOT_SERVICE, KILN_LABBOT_VERSION);
    if (!bots) return false;
    KilnLabBotInfo entries[KILN_LABBOT_MAX]{};
    for (auto& info : entries) info.size = sizeof info;
    uint32_t count = 0;
    if (bots->list(entries, KILN_LABBOT_MAX, &count) != KILN_OK) return false;
    for (uint32_t i = 0; i < count && i < KILN_LABBOT_MAX; ++i) {
        const auto& info = entries[i];
        if (info.phase != KILN_LABBOT_IN_GAME || info.name != kBot) continue;
        KilnObjectRef ref{};
        ref.size = sizeof ref;
        uint64_t session = 0;
        if (world->entity_open(owner, 1, KILN_WORLD_SERVER, 0, info.entity, &ref) != KILN_OK ||
            !players.now(info.entity, kiln::entitystamp::kPlayers, &session) ||
            world->position(info.entity, &origin) != KILN_OK)
            return false;
        rider = {ref.entity, ref.generation, ref.session, session};
        return true;
    }
    return false;
}

bool KILN_CALL pre(const RiderRecoveryTeleportRequest* request, uint64_t step) {
    ++before;
    return step && request->realm == 7 && scenario != 0;
}
bool KILN_CALL current(const RiderRecoveryTeleportRequest* request, uint64_t step) {
    ++worker;
    return step && request->realm == 7 && world->in_program() && scenario == 2;
}

void KILN_CALL moved(const KilnTeleportResult* result, void*) {
    const bool moved = result->status == KILN_TELEPORT_MOVED;
    const bool expected = scenario >= 2;
    const unsigned expected_pre = scenario >= 3 ? 0 : 1;
    const unsigned expected_worker = (scenario == 1 || scenario == 2) ? 1 : 0;
    double error = result->distance;
    if (scenario == 4) {
        const double parts[] = {result->position.x, result->position.y, result->position.z};
        error = 0;
        for (unsigned i = 0; i < 3; ++i) error += std::abs(parts[i] - pad_target[i] / 4294967296.0);
    }
    const bool pass = result->request == outstanding && before == expected_pre && worker == expected_worker &&
        moved == expected && (!expected || error < 0.05);
    char line[300];
    std::snprintf(line, sizeof line,
                  "rider-teleport-lab %s scenario=%u moved=%u pre=%u worker=%u distance=%.6f reason=%.*s",
                  pass ? "PASS" : "FAIL", scenario, moved, before.load(), worker.load(), error,
                  static_cast<int>(result->reason.len), result->reason.ptr);
    log(line);
    outstanding = 0;
    if (!pass || ++scenario == 5) {
        complete = true;
        log(pass ? "rider-teleport-lab DONE" : "rider-teleport-lab ABORT");
    }
}

void KILN_CALL tick(const KilnTickInfo* info, void*) {
    if (complete) return;
    if (!world) world = lookup<KilnWorldApi>(KILN_WORLD_SERVICE, KILN_WORLD_VERSION);
    if (!guard) guard = lookup<RiderRecoveryTeleportApi>(kRiderRecoveryTeleportService, kRiderRecoveryTeleportVersion);
    if (!world || !guard || (!rider.entity && !find_rider())) return;
    if (!deadline) deadline = info->step + 200;
    if (info->step > deadline) {
        complete = true;
        log("rider-teleport-lab FAIL timed out");
        return;
    }
    if (outstanding || !guard->ready()) return;
    before = 0;
    worker = 0;
    KilnResult rc = KILN_ERR_UNAVAILABLE;
    const KilnVec3 target{origin.x + 0.06 * (scenario + 1), origin.y + 0.15, origin.z};
    if (scenario >= 3) {
        KilnTeleportRequest ordinary{};
        ordinary.size = sizeof ordinary;
        ordinary.entity = rider.entity;
        ordinary.target = target;
        ordinary.callback = &moved;
        if (scenario == 4) {
            constexpr KilnEntity stock_pad = 3825468182u;  // stock spawn pad in the disposable lab world
            KilnObjectRef ref{};
            ref.size = sizeof ref;
            if (world->entity_open(owner, 1, KILN_WORLD_SERVER, rider.world, stock_pad, &ref) != KILN_OK) {
                log("rider-teleport-lab FAIL opening the stock pad");
                complete = true;
                return;
            }
            KilnAttachmentKey pad{ref.entity, ref.generation + 1, ref.session, 0};
            if (guard->pad_target(&rider, &pad, pad_target) == KILN_OK) {
                log("rider-teleport-lab FAIL stale pad admitted");
                complete = true;
                return;
            }
            pad.generation = ref.generation;
            if (guard->pad_target(&rider, &pad, pad_target) != KILN_OK) {
                log("rider-teleport-lab FAIL resolving the stock pad");
                complete = true;
                return;
            }
            ordinary.spawn_point = stock_pad;
            ordinary.flags = KILN_TELEPORT_FACE_YAW;  // exact stock pad target at yaw 0
        }
        rc = world->teleport(owner, &ordinary, &outstanding);
    } else {
        const auto fixed = [](double v) { return static_cast<int64_t>(std::llround(v * 4294967296.0)); };
        RiderRecoveryTeleportRequest req{sizeof req, 7, rider, {fixed(target.x), fixed(target.y), fixed(target.z)},
                                         &pre, &current, &moved, nullptr};
        if (scenario == 0) {
            ++req.rider.generation;
            const auto stale = guard->submit(&req, &outstanding);
            if (stale != KILN_ERR_UNAVAILABLE || outstanding) {
                log("rider-teleport-lab FAIL stale generation admitted");
                complete = true;
                return;
            }
            req.rider = rider;
        }
        rc = guard->submit(&req, &outstanding);
    }
    if (rc != KILN_OK || !outstanding) {
        complete = true;
        log("rider-teleport-lab FAIL submit refused");
    }
}
} // namespace

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* a, KilnOwner who, KilnPluginInfo* info) {
    api = a;
    owner = who;
    players.init(a);
    info->id = {"rider-teleport-lab", 18};
    info->version = {"1", 1};
    KilnHandle subscription = 0;
    return api->subscribe_tick(owner, KILN_TICK_PRE, &tick, nullptr, &subscription);
}
