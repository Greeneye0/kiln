// SPDX-License-Identifier: MIT
// Disposable exact-build fixture (dedicated lab server 27054986 only; an explicit test target, never staged in the
// bundle): a live forced numeric entity ID reuse under kiln.world's entity lifetime ledger (world.entity_incarnation).
//   1. spawn a stock creature A near the lab bot "Lifetime Fixture"; capture its incarnation and a kiln.world ref;
//   2. a task writes A through the ref (ecs_compare_exchange on a writable plain component: change, then restore);
//   3. destroy A; force the engine's next entity ID back to A's ID (the lab-only write of the counter this fixture
//      exists for) and spawn B: B gets A's ID; the counter is put back at once;
//   4. the ledger names a new incarnation; A's ref and incarnation refuse (validate STALE, same() 0, the task's write
//      STALE with nothing written); B's ref writes (a changed byte, then restored);
//   5. destroy B. Every line starts with "lifetime-lab "; the last is DONE or FAIL.
#include "../kiln_world_lifetime_internal.h"
#include "services/kiln_labbot.h"
#include "services/kiln_spawn.h"
#include "services/kiln_world.h"

#include <atomic>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <string_view>
#include <vector>

#include <windows.h>

namespace {
const KilnApi* api;
KilnOwner owner;
const KilnWorldApi* world;
const KilnSpawnApi* spawn;
const KilnWorldLifetimeInternalApi* life;
constexpr std::string_view kBot = "Lifetime Fixture";
constexpr char kTemplate[] = "Enemy_Wildbeast_Wolf_earlygame";
// candidate components for the write (the first one the entity has and kiln.world's write policy allows)
constexpr const char* kCandidates[] = {"SteeringAgent", "ActorInput", "AiPerception", "Velocity", "DynamicNetworkLocomotion",
                                       "ServerAnimationGraphInput", "LocomotionState", "ActorTimers", "AiAttackCooldowns",
                                       "MovementState", "Stamina", "Health", "OverrideLevel", "Faction"};

unsigned stage = 0, waits = 0, failures = 0;
KilnVec3 at{};
KilnEntity a = 0, b = 0;
uint32_t inc_a = 0, inc_b = 0, epoch_start = 0;
KilnObjectRef ref_a{}, ref_b{};
uint32_t component = 0, component_size = 0;
const char* component_name = nullptr;
std::atomic<int> task_state{0};  // 0 idle, 1 running, 2 done
struct TaskResult {
    KilnResult first = 0, second = 0, third = 0;
    uint32_t first_status = 0, second_status = 0, third_status = 0, first_flags = 0, second_flags = 0;
} task;

void logf(const char* fmt, ...) {
    char buf[600];
    va_list ap;
    va_start(ap, fmt);
    int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (n < 0) return;
    if (n >= static_cast<int>(sizeof buf)) n = sizeof buf - 1;
    api->log(owner, KILN_LOG_INFO, {buf, static_cast<size_t>(n)});
}

void check(bool ok, const char* what) {
    if (!ok) ++failures;
    logf("lifetime-lab %s %s", ok ? "PASS" : "FAIL", what);
}

template<class T>
const T* lookup(const char* name, uint32_t version) {
    const auto* p = static_cast<const T*>(api->service({name, std::strlen(name)}, version));
    return p && p->header.size >= sizeof(T) ? p : nullptr;
}

bool bot_position() {
    const auto* bots = lookup<KilnLabBotApi>(KILN_LABBOT_SERVICE, KILN_LABBOT_VERSION);
    if (!bots) return false;
    KilnLabBotInfo entries[KILN_LABBOT_MAX]{};
    for (auto& info : entries) info.size = sizeof info;
    uint32_t count = 0;
    if (bots->list(entries, KILN_LABBOT_MAX, &count) != KILN_OK) return false;
    for (uint32_t i = 0; i < count && i < KILN_LABBOT_MAX; ++i)
        if (entries[i].phase == KILN_LABBOT_IN_GAME && entries[i].name == kBot)
            return world->position(entries[i].entity, &at) == KILN_OK;
    return false;
}

KilnEntity spawn_one() {
    KilnSpawnRequest r{};
    r.size = KILN_SPAWN_REQUEST_V1_SIZE;
    r.flags = KILN_SPAWN_TRANSIENT;
    r.template_name = {kTemplate, sizeof kTemplate - 1};
    r.position = {at.x + 4, at.y, at.z + 4};
    r.tag = {"lifetime-lab", 12};
    r.origin = {"lifetime-lab", 12};
    KilnEntity e = 0;
    const KilnResult rc = spawn->spawn(&r, &e);
    if (rc != KILN_OK) logf("lifetime-lab spawn refused: %d", rc);
    return rc == KILN_OK ? e : 0;
}

bool open(KilnEntity e, KilnObjectRef* out) {
    *out = {};
    out->size = sizeof *out;
    return world->entity_open(owner, 1, KILN_WORLD_SERVER, 0, e, out) == KILN_OK;
}

uint32_t validate(const KilnObjectRef& r) {
    KilnObjectInfo info{};
    info.size = sizeof info;
    world->entity_validate(owner, &r, &info);
    return info.status;
}

// The engine's next entity ID: world + world.storage + items/storage.next_id (sigdb), as kiln.creature_control reads it.
uint32_t* next_id() {
    int64_t storage = -1, next = -1;
    if (api->constant({"world.storage", 13}, &storage) != KILN_OK || api->constant({"items/storage.next_id", 21}, &next) != KILN_OK ||
        storage < 0 || next <= 0)
        return nullptr;
    const uintptr_t w = api->server_world ? api->server_world() : 0;
    return w ? reinterpret_cast<uint32_t*>(w + static_cast<uintptr_t>(storage + next)) : nullptr;
}

bool pick_component(KilnEntity e) {
    for (const char* name : kCandidates) {
        const uint32_t hash = world->component_hash({name, std::strlen(name)});
        uint32_t size = 0;
        if (!hash || !world->component(e, hash, &size) || !size) continue;
        KilnEcsWritePolicy p{};
        p.size = sizeof p;
        const KilnResult rc = world->ecs_write_policy(KILN_WORLD_SERVER, hash, &p);
        logf("lifetime-lab policy %s: rc %d status %u size %u flags 0x%x why %u %s", name, rc, p.status, p.component_size, p.flags,
             p.why_code, p.why);
        if (rc == KILN_OK && p.status == KILN_ECS_OK && p.component_size == size && size <= 4096) {
            component = hash, component_size = size, component_name = name;
            return true;
        }
    }
    return false;
}

// One compare-exchange through `r` (expected = the bytes now): `flip` changes byte 0, else rewrites them unchanged.
KilnResult cas(const KilnObjectRef& r, KilnEntity e, bool flip, uint32_t* status, uint32_t* flags, std::vector<uint8_t>* before) {
    uint32_t size = 0;
    const auto* now = static_cast<const uint8_t*>(world->component(e, component, &size));
    std::vector<uint8_t> expected(component_size, 0), desired;
    if (now && size == component_size) std::memcpy(expected.data(), now, size);
    if (before) *before = expected;
    desired = expected;
    if (flip) desired[0] ^= 1;
    KilnMutationReply reply{};
    reply.size = sizeof reply;
    const KilnResult rc = world->ecs_compare_exchange(owner, &r, component, expected.data(), nullptr, desired.data(), component_size,
                                                      nullptr, &reply);
    *status = reply.status;
    *flags = reply.flags;
    return rc;
}

// task thread: the fresh ref writes (flip, then flip back)
void KILN_CALL write_fresh(void*) {
    std::vector<uint8_t> original;
    task.first = cas(ref_a, a, true, &task.first_status, &task.first_flags, &original);
    uint32_t s = 0, f = 0;
    task.third = cas(ref_a, a, true, &s, &f, nullptr);  // flips byte 0 back
    task.third_status = s;
    task_state.store(2, std::memory_order_release);
}

// task thread: after the reuse, A's ref refuses; B's writes (flip byte 0, then flip it back)
void KILN_CALL write_after(void*) {
    task.first = cas(ref_a, b, true, &task.first_status, &task.first_flags, nullptr);
    task.second = cas(ref_b, b, true, &task.second_status, &task.second_flags, nullptr);
    uint32_t f = 0;
    task.third = cas(ref_b, b, true, &task.third_status, &f, nullptr);
    task_state.store(2, std::memory_order_release);
}

void finish() {
    if (b && world->exists(b)) spawn->destroy(b);
    if (a && a != b && world->exists(a)) spawn->destroy(a);
    logf("lifetime-lab %s: %u failures; ledger epoch %u -> %u", failures ? "FAIL" : "DONE", failures, epoch_start,
         life ? life->epoch() : 0);
    stage = 99;
}

void KILN_CALL tick(const KilnTickInfo*, void*) {
    if (stage == 99) return;
    switch (stage) {
        case 0: {
            if (!world) world = lookup<KilnWorldApi>(KILN_WORLD_SERVICE, KILN_WORLD_VERSION);
            if (!spawn) spawn = lookup<KilnSpawnApi>(KILN_SPAWN_SERVICE, KILN_SPAWN_VERSION);
            if (!life) life = lookup<KilnWorldLifetimeInternalApi>(KILN_WORLD_LIFETIME_INTERNAL_SERVICE, KILN_WORLD_LIFETIME_INTERNAL_VERSION);
            if (!world || !spawn || !life || !bot_position()) return;
            char why[192] = "";
            if (life->ready(why, sizeof why) != KILN_OK) {
                logf("lifetime-lab FAIL the ledger does not cover the world: %s", why);
                ++failures;
                return finish();
            }
            epoch_start = life->epoch();
            a = spawn_one();
            if (!a) return finish();
            check(life->current(a, &inc_a) == KILN_OK && inc_a != 0, "a Kiln-spawned creature is born with an incarnation");
            check(open(a, &ref_a) && ref_a.generation == inc_a, "kiln.world's ref carries the incarnation as its generation");
            logf("lifetime-lab A id %u incarnation %u ref generation %u", a, inc_a, ref_a.generation);
            check(pick_component(a), "a component kiln.world's write policy allows on the creature");
            stage = component ? 1 : 3;
            return;
        }
        case 1:  // the fresh ref writes, from a task
            check(validate(ref_a) == KILN_ECS_OK, "A's ref validates while A lives");
            task_state.store(1);
            if (api->post(owner, &write_fresh, nullptr) != KILN_OK) {
                check(false, "a task could be posted");
                return finish();
            }
            stage = 2;
            waits = 0;
            return;
        case 2:
            if (task_state.load(std::memory_order_acquire) != 2) {
                if (++waits > 250) check(false, "the write task finished in time"), finish();
                return;
            }
            logf("lifetime-lab write through A's ref (%s): rc %d status %u flags 0x%x; restore rc %d status %u", component_name,
                 task.first, task.first_status, task.first_flags, task.third, task.third_status);
            check(task.first == KILN_OK && (task.first_flags & KILN_MUTATION_WRITTEN), "the fresh ref writes");
            check(task.third == KILN_OK, "and writes the byte back");
            stage = 3;
            return;
        case 3: {  // retire A, force its ID, spawn B under it
            const KilnResult rc = spawn->destroy(a);
            uint32_t now = 0;
            const KilnResult after = life->current(a, &now);
            check(rc == KILN_OK && !world->exists(a), "A is destroyed");
            check(after == KILN_ERR_NOT_FOUND, "A's ID has no incarnation once A is retired");
            check(life->same(a, inc_a) == 0, "A's incarnation is no longer current");
            uint32_t* counter = next_id();
            uint32_t saved = 0;
            if (!counter || !ReadProcessMemory(GetCurrentProcess(), counter, &saved, 4, nullptr)) {
                check(false, "the engine's next entity ID is readable");
                return finish();
            }
            const uint32_t forced = a;
            WriteProcessMemory(GetCurrentProcess(), counter, &forced, 4, nullptr);  // lab only: this fixture's purpose
            b = spawn_one();
            uint32_t later = 0;
            ReadProcessMemory(GetCurrentProcess(), counter, &later, 4, nullptr);
            const uint32_t restore = later > saved ? later : saved;
            WriteProcessMemory(GetCurrentProcess(), counter, &restore, 4, nullptr);
            logf("lifetime-lab counter %u forced to %u, after the spawn %u, restored to %u; B id %u", saved, forced, later, restore, b);
            check(b == a, "B was given A's numeric ID (forced reuse)");
            if (b != a) return finish();
            check(life->current(b, &inc_b) == KILN_OK && inc_b != 0 && inc_b != inc_a, "B has a new incarnation under the same ID");
            check(life->same(a, inc_a) == 0 && life->same(b, inc_b) == 1, "the stale incarnation refuses, the fresh one is current");
            check(open(b, &ref_b) && ref_b.generation == inc_b && ref_b.generation != ref_a.generation,
                  "a fresh ref names B's incarnation");
            check(validate(ref_a) == KILN_ECS_STALE, "A's ref is stale: the same ID names another entity");
            check(validate(ref_b) == KILN_ECS_OK, "B's ref validates");
            logf("lifetime-lab B id %u incarnation %u (A was %u); ledger epoch %u", b, inc_b, inc_a, life->epoch());
            if (!component) return finish();
            task_state.store(1);
            if (api->post(owner, &write_after, nullptr) != KILN_OK) return check(false, "a task could be posted"), finish();
            stage = 4;
            waits = 0;
            return;
        }
        case 4:
            if (task_state.load(std::memory_order_acquire) != 2) {
                if (++waits > 250) check(false, "the write task finished in time"), finish();
                return;
            }
            logf("lifetime-lab after reuse: A's ref rc %d status %u flags 0x%x; B's ref rc %d status %u flags 0x%x; restore rc %d "
                 "status %u", task.first, task.first_status, task.first_flags, task.second, task.second_status, task.second_flags,
                 task.third, task.third_status);
            check(task.first_status == KILN_ECS_STALE && !(task.first_flags & KILN_MUTATION_WRITTEN),
                  "the stale handle's write refuses (STALE), nothing written");
            check(task.second == KILN_OK && (task.second_flags & KILN_MUTATION_WRITTEN), "the fresh handle writes");
            check(task.third == KILN_OK, "and writes the byte back");
            check(life->epoch() == epoch_start, "no invalidation during the fixture");
            return finish();
        default: return;
    }
}
}  // namespace

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* a_, KilnOwner who, KilnPluginInfo* info) {
    api = a_;
    owner = who;
    info->id = {"lifetime-lab", 12};
    info->version = {"1", 1};
    KilnHandle subscription = 0;
    return api->subscribe_tick(owner, KILN_TICK_PRE, &tick, nullptr, &subscription);
}
