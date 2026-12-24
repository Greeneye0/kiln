// SPDX-License-Identifier: MIT
// The commands' queues (program.cpp) across server worlds (since 0.2.0-dev.33.24; one point oh's ControlTarget review,
// v1-ct-review REVIEW.md:64): CreatureCommands and the NPC commands are queued on the tick thread and sent as the game's
// events by kiln_creatures in the next step. A command queued in the last tick before a server world stopped was sent in the
// next world's first step with an entity id of the old world. The queues now empty at the server world's STOPPING, and at
// its STARTED for a core that cannot report STOPPING, as the replication marks do.
//
// Nothing can be sent here (the game's event emitter is not resolved), so kiln_creatures says it dropped each command it
// tried: a step that tries none sent none.
#include <cstdarg>

#include "../program.cpp"

#include <cstdio>
#include <string>
#include <vector>

namespace kcr {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 1;
uint64_t g_step = 0;
Fns fn;
Features F;
std::vector<std::string> g_logs;
void logf(int, const char* fmt, ...) {
    char buf[512];
    va_list a;
    va_start(a, fmt);
    std::vsnprintf(buf, sizeof buf, fmt, a);
    va_end(a);
    g_logs.emplace_back(buf);
    std::printf("%s\n", buf);
}
int64_t m_to_fixed(double m) { return static_cast<int64_t>(m * 4294967296.0); }
void motion_emit(const std::function<bool(const KilnNpcCommand&)>&) {}
}  // namespace kcr

namespace {
int checks = 0, failures = 0;
#define CHECK(c) do { ++checks; if (!(c)) { ++failures; std::printf("FAIL %d: %s\n", __LINE__, #c); } } while (0)

KilnWorldEventFn lifecycle = nullptr;
void* lifecycle_user = nullptr;
KilnResult KILN_CALL subscribe(KilnOwner, KilnWorldEventFn fn, void* user, KilnHandle* out) {
    lifecycle = fn;
    lifecycle_user = user;
    *out = 1;
    return KILN_OK;
}
void world_event(uint32_t event, uint32_t kind = KILN_WORLD_SERVER) {
    KilnWorldEvent e{};
    e.size = sizeof e;
    e.event = event;
    e.kind = kind;
    if (lifecycle) lifecycle(&e, lifecycle_user);
}

std::string str(KilnStr s) { return std::string(s.ptr, s.len); }
KilnProgramEachFn commands = nullptr;
KilnResult KILN_CALL reg(KilnOwner, const KilnProgramDesc* d, KilnHandle* out) {
    if (str(d->name) == "kiln_creatures") {
        commands = d->each;
        *out = 1;
        return KILN_OK;
    }
    *out = 2;  // a marks program
    return KILN_OK;
}
int32_t KILN_CALL slot(KilnHandle h, int32_t kind, KilnStr name) {
    if (h != 1 || kind != KILN_SLOT_EVENT_OUT) return h == 2 && kind == KILN_SLOT_WRITE ? 1 : -1;
    for (int i = 0; i < kcr::EV_COUNT; ++i)
        if (str(name) == kcr::kEvents[i]) return 1 + i;
    return -1;
}
KilnResult KILN_CALL info(KilnHandle, KilnWorldProgramInfo* out) {
    out->state = KILN_PROGRAM_ACTIVE;
    return KILN_OK;
}
KilnResult KILN_CALL declare(KilnOwner, KilnStr, const KilnStr*, uint32_t) { return KILN_OK; }
KilnResult KILN_CALL no_symbol(KilnStr, uintptr_t* out) {
    *out = 0;
    return KILN_ERR_NOT_FOUND;
}

// One step of kiln_creatures in a world: how many commands it tried to send.
size_t step() {
    const size_t before = kcr::g_logs.size();
    uint64_t iter[1 + kcr::EV_COUNT] = {};
    commands(nullptr, iter, 0, nullptr);
    size_t tried = 0;
    for (size_t i = before; i < kcr::g_logs.size(); ++i)
        if (kcr::g_logs[i].find("dropped") != std::string::npos) ++tried;
    return tried;
}

KilnResult queue_attack(KilnEntity entity, KilnEntity target) {
    KilnCreatureCommand c{};
    c.size = sizeof c;
    c.kind = KILN_CREATURE_CMD_ATTACK;
    c.entity = entity;
    c.target = target;
    c.value = 1;
    return kcr::program_command(&c);
}
KilnResult queue_control(KilnEntity entity, KilnEntity target) {
    KilnCreatureCommand c{};
    c.size = sizeof c;
    c.kind = KILN_CREATURE_CMD_CONTROL;
    c.entity = entity;
    c.target = target;
    return kcr::program_command(&c);
}
KilnResult queue_npc(uint32_t npc) {
    KilnNpcCommand c{};
    c.size = sizeof c;
    c.type = KILN_NPC_CMD_GOTO;
    c.npc_id = npc;
    c.rotation[3] = 1;
    return kcr::program_npc_command(&c);
}
}  // namespace

int main() {
    KilnApi api{};
    api.size = sizeof api;
    api.subscribe_world = &subscribe;
    api.symbol = &no_symbol;
    kcr::g_api = &api;
    kcr::F.commands = true;
    KilnWorldApi w{};
    w.header.size = sizeof w;
    w.register_program = &reg;
    w.program_slot = &slot;
    w.program_info = &info;
    w.write_declare = &declare;
    kcr::program_register(&w);
    CHECK(commands != nullptr);
    CHECK(lifecycle != nullptr);
    CHECK(kcr::program_commands_active());
    if (!commands || !lifecycle) {
        std::printf("program queue: %d checks, %d failures\n", checks, failures);
        return 1;
    }

    // The harness: a command queued in a world is tried in its next step.
    world_event(KILN_WORLD_STARTED);
    CHECK(queue_attack(5001, 5002) == KILN_OK);
    CHECK(queue_npc(77) == KILN_OK);
    CHECK(step() == 2);
    CHECK(step() == 0);  // sent once

    // Queued in the last tick, then the server world stops: nothing of it goes out in the next world.
    CHECK(queue_control(5001, 5002) == KILN_OK);
    CHECK(queue_attack(5003, 5004) == KILN_OK);
    CHECK(queue_npc(78) == KILN_OK);
    world_event(KILN_WORLD_STOPPING);
    {
        std::lock_guard lock(kcr::g_mu);
        CHECK(kcr::g_queue.empty());
        CHECK(kcr::g_npc_queue.empty());
    }
    world_event(KILN_WORLD_STARTED);
    CHECK(step() == 0);

    // A core that cannot report STOPPING: the next world's STARTED empties the queues.
    CHECK(queue_control(6001, 6002) == KILN_OK);
    CHECK(queue_npc(79) == KILN_OK);
    world_event(KILN_WORLD_STARTED);
    CHECK(step() == 0);

    // A client world's events leave the server world's commands alone (a host's client world stops on its own).
    CHECK(queue_attack(7001, 7002) == KILN_OK);
    CHECK(queue_npc(80) == KILN_OK);
    world_event(KILN_WORLD_STOPPING, KILN_WORLD_CLIENT);
    world_event(KILN_WORLD_STARTED, KILN_WORLD_CLIENT);
    CHECK(step() == 2);

    // The next world's own commands go out as before.
    CHECK(queue_control(8001, 8002) == KILN_OK);
    CHECK(step() == 1);

    // More than 256 queued creature or NPC commands in one step are accepted and warn once (W24).
    const size_t logs_before = kcr::g_logs.size();
    for (uint32_t i = 0; i < 300; ++i) CHECK(queue_attack(9000 + i, 5002) == KILN_OK);
    for (uint32_t i = 0; i < 300; ++i) CHECK(queue_npc(1000 + i) == KILN_OK);
    size_t warned_creature = 0, warned_npc = 0;
    for (size_t i = logs_before; i < kcr::g_logs.size(); ++i) {
        if (kcr::g_logs[i].find("creature command") != std::string::npos) ++warned_creature;
        if (kcr::g_logs[i].find("NPC command") != std::string::npos) ++warned_npc;
    }
    CHECK(warned_creature == 1 && warned_npc == 1);
    CHECK(step() == 600);

    std::printf("program queue: %d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
