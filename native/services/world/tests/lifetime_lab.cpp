// SPDX-License-Identifier: MIT
// Disposable exact-build fixture (dedicated lab server 27054986 only; an explicit test target, never staged in the
// bundle): a live forced numeric entity ID reuse under kiln.world's entity lifetime ledger (world.entity_incarnation).
//   1. spawn a stock creature A near the lab bot "Lifetime Fixture"; capture its incarnation and a kiln.world ref;
//   2. a kiln.tasks AFTER_STEP body (a pool worker between frames) writes A through the ref (ecs_compare_exchange on a
//      writable plain component: change, then restore);
//   3. destroy A; force the engine's entity ID counter to one below A's ID (the engine takes ++counter; the lab-only
//      write this fixture exists for) and spawn B: B gets A's ID; the counter is put back at once;
//   4. the ledger names a new incarnation; A's ref and incarnation refuse (validate STALE, same() 0), and so does a ref
//      that differs from B's fresh one only in its generation (A's incarnation): the ABA case. Compare-exchange writes
//      (after-step bodies again) through both stale handles refuse STALE with nothing written; B's fresh ref writes (a
//      changed byte, then restored);
//   5. kiln.world's tracked writes (write_submit), the queued path mods use: a request for A submitted before the reuse
//      runs after B took A's ID and is refused (NO_COMPONENT), B unchanged; a request for B writes (DONE), then restores;
//   6. destroy B. Every line starts with "lifetime-lab "; the last is "DONE: ..." or "FAIL: ...".
#include "../kiln_world_lifetime_internal.h"
#include "services/kiln_labbot.h"
#include "services/kiln_spawn.h"
#include "services/kiln_tasks.h"
#include "services/kiln_world.h"

#include <atomic>
#include <cstddef>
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
const KilnTasksApi* tasks;
constexpr std::string_view kBot = "Lifetime Fixture";
constexpr char kTemplate[] = "Enemy_Wildbeast_Wolf_earlygame";
// candidate components for the write (the first one the entity has and kiln.world's write policy allows)
constexpr const char* kCandidates[] = {"SteeringAgent", "ActorInput", "AiPerception", "Velocity", "DynamicNetworkLocomotion",
                                       "ServerAnimationGraphInput", "LocomotionState", "ActorTimers", "AiAttackCooldowns",
                                       "MovementState", "Stamina", "Health", "OverrideLevel", "Faction"};

unsigned stage = 0, waits = 0, failures = 0;
bool declared = false;  // write_declare took SteeringAgent for the tracked writes
constexpr unsigned kSettle = 40;  // ticks after a spawn before a ref is taken: a new creature's layout settles first
KilnVec3 at{};
KilnEntity a = 0, b = 0;
uint32_t inc_a = 0, inc_b = 0, epoch_start = 0;
KilnObjectRef ref_a{}, ref_b{}, forged{};
uint32_t component = 0, component_size = 0;
uint8_t tracked_fresh_byte = 0;
const char* component_name = nullptr;
// The compare-exchange path: a list of writes run in order by kiln.tasks AFTER_STEP bodies (a pool worker, after the
// server step's Post: between frames, where the engine's write gate can be taken). An attempt the gate or the ledger
// could not answer this step (BUSY, UNREADABLE) or a value the frame changed under it (CONFLICT) waits for the next
// step; any other answer is the op's result.
struct CasOp {
    const char* what;
    const KilnObjectRef* ref;
    const KilnEntity* entity;
    bool flip;  // flip byte 0 (the restore flips it back)
    KilnResult rc = 0;
    uint32_t status = 0xFFFFFFFFu, flags = 0, why = 0, attempts = 0;
};
std::vector<CasOp> ops;
size_t op_next = 0;
std::atomic<int> run_state{0};  // 0 idle, 1 submitted, 2 the body returned (done delivered)
unsigned run_rounds = 0, run_busy = 0, run_unreadable = 0, run_conflict = 0;
uint32_t run_reasons[64] = {};  // the gate's busy reasons seen (kiln.internal.engine's Reason)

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
    // the reload epoch is the owner: kiln.world's writes take only the opening owner's refs
    return world->entity_open(owner, owner, KILN_WORLD_SERVER, 0, e, out) == KILN_OK;
}

uint32_t validate(const KilnObjectRef& r, KilnObjectInfo* out = nullptr) {
    KilnObjectInfo info{};
    info.size = sizeof info;
    world->entity_validate(owner, &r, &info);
    if (out) *out = info;
    return info.status;
}

// ---- tracked writes (write_submit): the component flipped through a change callback ----
struct Tracked {
    std::atomic<int> state{0};  // 0 none, 1 submitted, 2 answered
    uint32_t status = 0xFFFFFFFFu, flags = 0;
    char reason[200] = "";
    uint8_t before = 0, after = 0;
} tracked_stale, tracked_fresh, tracked_back;
bool KILN_CALL flip_byte0(KilnEntity, void* data, uint32_t size, void*) {
    if (!size) return false;
    static_cast<uint8_t*>(data)[0] ^= 1;
    return true;
}
void KILN_CALL tracked_done(const KilnWorldWriteResult* r, void* user) {
    auto* t = static_cast<Tracked*>(user);
    t->status = r->status;
    t->flags = r->flags;
    const size_t n = r->reason.len < sizeof t->reason - 1 ? r->reason.len : sizeof t->reason - 1;
    if (n) std::memcpy(t->reason, r->reason.ptr, n);
    t->reason[n] = 0;
    if (r->before && r->length) t->before = static_cast<const uint8_t*>(r->before)[0];
    if (r->after && r->length) t->after = static_cast<const uint8_t*>(r->after)[0];
    t->state.store(2, std::memory_order_release);
}
bool submit(KilnEntity e, Tracked* t) {
    KilnWorldWriteRequest r{};
    r.size = sizeof r;
    r.entity = e;
    r.component = component;
    r.change = &flip_byte0;
    r.callback = &tracked_done;
    r.user = t;
    r.mod_id = {"lifetime-lab", 12};
    uint64_t ticket = 0;
    const KilnResult rc = world->write_submit(owner, &r, &ticket);
    if (rc != KILN_OK) logf("lifetime-lab write_submit refused: %d", rc);
    t->state.store(rc == KILN_OK ? 1 : 2);
    return rc == KILN_OK;
}
uint8_t byte0(KilnEntity e) {
    uint32_t size = 0;
    const auto* p = static_cast<const uint8_t*>(world->component(e, component, &size));
    return p && size ? p[0] : 0;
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

// One compare-exchange through `r`, on a task worker: expected = the bytes now (a stable snapshot through the same
// ref; zeros when the ref no longer reads, so a stale ref still reaches the write's own refusal); `flip` changes byte 0.
void cas_once(CasOp& o) {
    std::vector<uint8_t> expected(component_size, 0), desired;
    uint32_t required = 0;
    world->ecs_snapshot(owner, o.ref, component, expected.data(), component_size, &required);
    desired = expected;
    if (o.flip) desired[0] ^= 1;
    KilnMutationReply reply{};
    reply.size = sizeof reply;
    o.rc = world->ecs_compare_exchange(owner, o.ref, component, expected.data(), nullptr, desired.data(), component_size, nullptr,
                                       &reply);
    o.status = reply.status;
    o.flags = reply.flags;
    o.why = reply.why_code;
    ++o.attempts;
    if (reply.status == KILN_ECS_BUSY && reply.engine_reason < 64) ++run_reasons[reply.engine_reason];
}

void KILN_CALL run_body(const KilnTaskRun*, void*) {
    while (op_next < ops.size()) {
        CasOp& o = ops[op_next];
        cas_once(o);
        if (o.status == KILN_ECS_BUSY) return void(++run_busy);
        if (o.status == KILN_ECS_UNREADABLE) return void(++run_unreadable);
        if (o.status == KILN_ECS_CONFLICT) return void(++run_conflict);
        ++op_next;
    }
}
void KILN_CALL run_done(KilnHandle task, uint32_t state, void*) {
    if (state != KILN_TASK_COMPLETED) logf("lifetime-lab   the write task ended in state %u", state);
    if (tasks) tasks->release(owner, task);
    run_state.store(2, std::memory_order_release);
}

bool submit_run() {
    KilnTaskInfo info{};
    info.size = sizeof info;
    info.flags = KILN_TASK_AFTER_STEP;
    info.name = {"lifetime-lab writes", 19};
    KilnHandle h = 0;
    uint32_t refusal = 0;
    run_state.store(1, std::memory_order_release);
    if (tasks->submit(owner, &info, &run_body, &run_done, nullptr, &h, &refusal) == KILN_OK) return true;
    logf("lifetime-lab kiln.tasks refused the write task: refusal %u", refusal);
    run_state.store(0);
    return false;
}

// Starts a list of writes; pump() each tick: true once every op has its answer (or the bound ran out).
void start_ops(std::vector<CasOp> list) {
    ops = std::move(list);
    op_next = 0;
    run_rounds = run_busy = run_unreadable = run_conflict = 0;
    std::memset(run_reasons, 0, sizeof run_reasons);
    run_state.store(0);
}
bool pump() {
    if (run_state.load(std::memory_order_acquire) == 1) return false;  // a body is queued or running
    if (op_next >= ops.size()) return true;
    if (++run_rounds > 600) {
        logf("lifetime-lab   gave up after %u steps: %u busy, %u unreadable, %u conflicts", run_rounds - 1, run_busy, run_unreadable,
             run_conflict);
        return true;
    }
    return !submit_run();
}
void log_ops(const char* phase) {
    char reasons[200] = "";
    size_t n = 0;
    for (uint32_t r = 0; r < 64 && n < sizeof reasons - 16; ++r)
        if (run_reasons[r]) n += std::snprintf(reasons + n, sizeof reasons - n, " %u:%u", r, run_reasons[r]);
    logf("lifetime-lab %s: %u steps, %u busy (gate reasons%s), %u unreadable, %u conflicts", phase, run_rounds, run_busy,
         n ? reasons : " none", run_unreadable, run_conflict);
    for (const CasOp& o : ops)
        logf("lifetime-lab   %s: rc %d status %u why %u flags 0x%x after %u attempts", o.what, o.rc, o.status, o.why, o.flags,
             o.attempts);
}
bool written(const CasOp& o) { return o.rc == KILN_OK && o.status == KILN_ECS_OK && (o.flags & KILN_MUTATION_WRITTEN); }
bool refused_stale(const CasOp& o) {
    return o.status == KILN_ECS_STALE && o.why == KILN_ECS_WRITE_WHY_REF && !(o.flags & KILN_MUTATION_WRITTEN);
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
            if (!tasks) tasks = lookup<KilnTasksApi>(KILN_TASKS_SERVICE, KILN_TASKS_VERSION);
            if (!world || !spawn || !life || !tasks || !bot_position()) return;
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
            stage = 5;
            waits = 0;
            return;
        }
        case 5: {  // A settled: take its ref
            if (++waits < kSettle) return;
            uint32_t now = 0;
            check(life->current(a, &now) == KILN_OK && now == inc_a, "A keeps its incarnation while it lives");
            check(open(a, &ref_a) && ref_a.generation == inc_a, "kiln.world's ref carries the incarnation as its generation");
            logf("lifetime-lab A id %u incarnation %u ref generation %u", a, inc_a, ref_a.generation);
            check(pick_component(a), "a component kiln.world's write policy allows on the creature");
            stage = component ? 1 : 3;
            return;
        }
        case 1: {  // the fresh ref writes, from a task worker after the step
            const uint32_t v = validate(ref_a);
            logf("lifetime-lab validate A's ref: status %u", v);
            check(v == KILN_ECS_OK, "A's ref validates while A lives");
            start_ops({{"A's fresh ref writes", &ref_a, &a, true}, {"A's fresh ref writes the byte back", &ref_a, &a, true}});
            stage = 2;
            return;
        }
        case 2:
            if (!pump()) return;
            log_ops("writes through A's ref");
            check(written(ops[0]), "the fresh ref writes (compare-exchange from a task worker)");
            check(written(ops[1]), "and writes the byte back");
            stage = 3;
            return;
        case 3: {  // retire A, force its ID, spawn B under it
            // a tracked write for A, submitted now; it runs in the write program's next update, after B has A's ID
            if (declared && component) submit(a, &tracked_stale);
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
            const uint32_t forced = a - 1;  // the engine takes ++counter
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
            check(validate(ref_a) == KILN_ECS_STALE, "A's ref is stale: the same ID names another entity");
            logf("lifetime-lab B id %u incarnation %u (A was %u); ledger epoch %u", b, inc_b, inc_a, life->epoch());
            stage = 6;
            waits = 0;
            return;
        }
        case 6: {  // B settled: its fresh ref, and a forged one that differs only in the generation
            if (++waits < kSettle) return;
            uint32_t now = 0;
            check(life->current(b, &now) == KILN_OK && now == inc_b, "B keeps its incarnation while it lives");
            check(open(b, &ref_b) && ref_b.generation == inc_b && ref_b.generation != ref_a.generation,
                  "a fresh ref names B's incarnation");
            forged = ref_b;
            forged.generation = inc_a;
            const uint32_t va = validate(ref_a), vb = validate(ref_b), vf = validate(forged);
            logf("lifetime-lab validate after reuse: A's ref %u, B's ref %u, B's ref with A's incarnation %u", va, vb, vf);
            check(va == KILN_ECS_STALE, "A's ref stays stale");
            check(vb == KILN_ECS_OK, "B's ref validates");
            check(vf == KILN_ECS_STALE, "B's ref carrying A's incarnation is stale (ABA: same ID, session and layout)");
            if (!component) return finish();
            if (declared) {
                logf("lifetime-lab tracked write asked for A, run after the reuse: state %d status %u flags 0x%x reason \"%s\"",
                     tracked_stale.state.load(), tracked_stale.status, tracked_stale.flags, tracked_stale.reason);
                check(tracked_stale.state.load() == 2 && tracked_stale.status == KILN_WORLD_WRITE_NO_COMPONENT,
                      "the tracked write asked for A is refused once B has A's ID (NO_COMPONENT), nothing written");
                tracked_fresh_byte = byte0(b);
                submit(b, &tracked_fresh);
                stage = 8;
                waits = 0;
                return;
            }
            stage = 10;
            return;
        }
        case 8:  // the tracked write for B: done, the byte flipped; then flip it back
            if (tracked_fresh.state.load(std::memory_order_acquire) != 2) {
                if (++waits > 300) check(false, "the tracked write for B was answered in time"), finish();
                return;
            }
            logf("lifetime-lab tracked write for B: status %u flags 0x%x reason \"%s\" byte0 %u -> %u (read before %u, now %u)",
                 tracked_fresh.status, tracked_fresh.flags, tracked_fresh.reason, tracked_fresh.before, tracked_fresh.after,
                 tracked_fresh_byte, byte0(b));
            check(tracked_fresh.status == KILN_WORLD_WRITE_DONE && tracked_fresh.after == (tracked_fresh.before ^ 1),
                  "the tracked write for B (the fresh handle) writes");
            submit(b, &tracked_back);
            stage = 9;
            waits = 0;
            return;
        case 9:
            if (tracked_back.state.load(std::memory_order_acquire) != 2) {
                if (++waits > 300) check(false, "the tracked write back was answered in time"), finish();
                return;
            }
            check(tracked_back.status == KILN_WORLD_WRITE_DONE, "and the tracked write back restores the byte");
            stage = 10;
            return;
        case 10:  // the compare-exchange path from a task worker after the step
            start_ops({{"A's stale ref (after the reuse)", &ref_a, &b, true},
                       {"the forged ref (B's with A's incarnation)", &forged, &b, true},
                       {"B's fresh ref writes", &ref_b, &b, true},
                       {"B's fresh ref writes the byte back", &ref_b, &b, true}});
            stage = 4;
            return;
        case 4:
            if (!pump()) return;
            log_ops("writes after the reuse");
            check(refused_stale(ops[0]), "the stale handle's write refuses (STALE, the ref no longer names the entity), nothing written");
            check(refused_stale(ops[1]),
                  "the forged handle's write (A's incarnation on B) refuses (STALE, the ref no longer names the entity), nothing "
                  "written");
            check(written(ops[2]), "the fresh handle writes");
            check(written(ops[3]), "and writes the byte back");
            check(life->epoch() == epoch_start, "no invalidation during the fixture");
            return finish();
        default: return;
    }
}

// on_ready: the tracked writes' component list (a native service has no manifest), before the server world registers
void KILN_CALL ready(void*) {
    const auto* w = lookup<KilnWorldApi>(KILN_WORLD_SERVICE, KILN_WORLD_VERSION);
    const KilnStr names[] = {{"SteeringAgent", 13}};
    const KilnResult rc = w && w->write_declare ? w->write_declare(owner, {"lifetime-lab", 12}, names, 1) : KILN_ERR_UNAVAILABLE;
    declared = rc == KILN_OK;
    logf("lifetime-lab write_declare SteeringAgent: %d", rc);
}
}  // namespace

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* a_, KilnOwner who, KilnPluginInfo* info) {
    api = a_;
    owner = who;
    info->id = {"lifetime-lab", 12};
    info->version = {"1", 1};
    if (info->size >= offsetof(KilnPluginInfo, on_ready) + sizeof(void*)) info->on_ready = &ready;
    KilnHandle subscription = 0;
    return api->subscribe_tick(owner, KILN_TICK_PRE, &tick, nullptr, &subscription);
}
