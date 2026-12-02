// SPDX-License-Identifier: MIT
// Explicit fixture DLL for a disposable server. Never staged by a release.
#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <string_view>

#include "../../../core/src/entity_stamp.h"
#include "kiln_hook.hpp"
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
int32_t before_drop;
KilnVec3 floor;
constexpr std::string_view name = "Rider Fall Fixture";
kiln::MidHook2 inject, verify;
using CurrentEntity = uint32_t* (*)(void*, uint32_t*);
CurrentEntity current_entity;
intptr_t fall_frame;
intptr_t fall_percent;
std::atomic<KilnEntity> injected_body{0};
std::atomic<bool> inserted{false}, settled{false};
std::atomic<KilnEntity> dropping_body{0};
std::atomic<uint64_t> ordinary_step{0};
std::atomic<float> ordinary_fraction{0}, ordinary_distance{0};

float* fall_sample(const KilnRegisters& registers, KilnEntity target) {
    if (!target || !registers.r15 || !registers.rbp) return nullptr;
    __try {
        uint32_t id = 0;
        const auto* current = current_entity(reinterpret_cast<void*>(registers.r15), &id);
        if (!current || *current != target) return nullptr;
        const auto* data = *reinterpret_cast<uint8_t**>(registers.rbp + fall_frame);
        return data ? reinterpret_cast<float*>(const_cast<uint8_t*>(data) + fall_percent) : nullptr;
    } __except (1) {
        return nullptr;
    }
}

void inject_fall(KilnRegisters& registers) {
    if (auto* pct = fall_sample(registers, injected_body.load(std::memory_order_acquire)); pct && !inserted.exchange(true))
        *pct = 1.0f;
}

void verify_fall(KilnRegisters& registers) {
    if (auto* pct = fall_sample(registers, injected_body.load(std::memory_order_acquire)); pct && inserted.load(std::memory_order_acquire)) {
        settled.store(*pct == -1.0f, std::memory_order_release);
        injected_body.store(0, std::memory_order_release);
    }
    // After release only observe. Require the natural, positive fraction and the measured distance at infliction.
    const auto* pct = fall_sample(registers, dropping_body.load(std::memory_order_acquire));
    if (!pct || !std::isfinite(*pct) || *pct <= 0 || !std::isfinite(pct[-1]) || pct[-1] < 23 || pct[-1] > 28)
        return;
    KilnTickInfo tick{sizeof(KilnTickInfo)};
    if (api->tick_info(&tick) != KILN_OK) return;
    ordinary_fraction.store(*pct, std::memory_order_relaxed);
    ordinary_distance.store(pct[-1], std::memory_order_relaxed);
    ordinary_step.store(tick.step, std::memory_order_release);
}

bool install_probe() {
    uintptr_t at = 0, entity = 0;
    int64_t frame = 0, pct = 0;
    auto str = [](std::string_view s) { return KilnStr{s.data(), s.size()}; };
    if (!api->feature(str("combat.falls")) || api->symbol(str("combat/FallCheck"), &at) != KILN_OK ||
        api->symbol(str("world/CurrentEntityId"), &entity) != KILN_OK ||
        api->constant(str("combat/fall.frame"), &frame) != KILN_OK || frame < 0x80 || frame > 0xFF ||
        api->constant(str("combat/fall.pct"), &pct) != KILN_OK || pct != 0xC) return false;
    current_entity = reinterpret_cast<CurrentEntity>(entity);
    fall_frame = frame - 0x100;
    fall_percent = pct;
    return inject.install(api, owner, at, &inject_fall, "rider-fall-lab/inject", 10) &&
           verify.install(api, owner, at, &verify_fall, "rider-fall-lab/verify", -10);
}

void log(const char* message) {
    api->log(owner, KILN_LOG_INFO, {message, std::strlen(message)});
}
void fail(const char* message) {
    injected_body.store(0, std::memory_order_release);
    dropping_body.store(0, std::memory_order_release);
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
        if (combat->health(child, &hp) != KILN_OK || !hp.has_actor || hp.dead || hp.invulnerable || hp.current <= 10)
            return fail("bot not healthy with an Actor and Kiln god mode off");
        before = hp.current;
        log("rider-fall-lab PASS: core hold acquired; stale generation and player session refused");
        deadline = tick->step + 120;
        stage = 5;
        return;
    }
    if (tick->step > deadline) return fail("step deadline expired");
    KilnHealth hp{sizeof(KilnHealth)};
    if (combat->health(child, &hp) != KILN_OK) return fail("lost bot HP");
    if (stage == 5) {
        if (tick->step + 110 > deadline) return;
        if (!fall->valid(hold) || !install_probe()) return fail("cannot stage the infliction hook probe");
        injected_body.store(child, std::memory_order_release);
        stage = 1;
        return;
    }
    if (stage == 1) {
        if (!inserted.load(std::memory_order_acquire) || injected_body.load(std::memory_order_acquire)) return;
        if (!settled.load(std::memory_order_acquire) || hp.current != before || !fall->valid(hold))
            return fail("the stock infliction hook did not settle the synthetic lethal fall on the armed rider");
        log("rider-fall-lab PASS: production infliction hook settled a synthetic lethal fall on the armed mortal bot");
        KilnDamageRequest request{};
        request.size = sizeof request;
        request.target = child;
        request.amount = 7;
        if (combat->damage(owner, &request, &hit) != KILN_OK || !hit) return fail("ordinary hit was refused");
        stage = 2;
        return;
    }
    if (stage == 2) {
        KilnHitStatus damage{sizeof(KilnHitStatus)};
        if (combat->hit_status(hit, &damage) != KILN_OK || damage.state == KILN_HIT_QUEUED) return;
        if (damage.state != KILN_HIT_APPLIED || damage.health_after >= damage.health_before || hp.current <= 0)
            return fail("the specific ordinary hit did not damage the living protected bot");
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
        before_drop = hp.current;
        dropping_body.store(child, std::memory_order_release);
        stage = 3;
        deadline = tick->step + 360;
        return;
    }
    if (stage == 3 && hp.current == 0) {
        dropping_body.store(0, std::memory_order_release);
        const auto witnessed = ordinary_step.load(std::memory_order_acquire);
        const auto fraction = ordinary_fraction.load(std::memory_order_relaxed);
        if (!witnessed || witnessed > tick->step || tick->step - witnessed > 2 || std::ceil(fraction * hp.max) < before_drop)
            return fail("death had no matching lethal ordinary fall infliction after release");
        char line[160];
        std::snprintf(line, sizeof line, "rider-fall-lab PASS: ordinary native fall %.2f m, damage fraction %.3f, step %llu, HP %d to 0 by step %llu",
                      ordinary_distance.load(std::memory_order_relaxed), fraction, static_cast<unsigned long long>(witnessed),
                      before_drop, static_cast<unsigned long long>(tick->step));
        log(line);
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
