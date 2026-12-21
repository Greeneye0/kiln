// SPDX-License-Identifier: MIT
// control_target (since 1.0; CreatureRef.ControlledTarget): what a creature holds through KILN_CREATURE_CMD_CONTROL. The
// real program.cpp: its command queue, the command program's run (cmd_each) through a faked emitter, the world events and
// the read. The game's control_combat_target is played by step() below as docs/re/creatures.md 2.7 reads it: in the step
// after an event went out, the last event of a controller writes its ControlCombatTarget.targetId; the field is cleared by
// the test where the game clears it (the controller's action changed). The field sits at a shifted offset that only the
// fake reflection names, so the read can only find it by reflection. The game's program iterates only entities with Actor
// and ControlCombatTarget, and so does the fake.
#include "../program.cpp"

#include <cstdarg>
#include <cstdio>
#include <map>
#include <set>
#include <string>
#include <vector>

namespace kcr {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 1;
uint64_t g_step = 0;
Layout L;
Fns fn;
Features F;

std::vector<std::string> g_logs;
void logf(int, const char* fmt, ...) {
    char buf[512];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    g_logs.emplace_back(buf);
}
int64_t m_to_fixed(double m) { return static_cast<int64_t>(m * 4294967296.0); }
void motion_emit(const std::function<bool(const KilnNpcCommand&)>&) {}
// the marks programs' side (layers.cpp in the plugin): nothing pending here
bool marks_pending() { return false; }
void mark_snapshot(std::unordered_map<KilnEntity, uint32_t>* out) { out->clear(); }
void mark_done(const std::vector<KilnEntity>&, uint32_t) {}
int g_marks_cleared = 0;
void marks_clear() { ++g_marks_cleared; }

// ---- the world ------------------------------------------------------------------------------------------------------
constexpr uint32_t kSize = 0x28, kOff = 0x10;  // a shifted targetId: the build's reflection says where it is
bool g_tick = true;
uintptr_t g_world = 0x3000;
struct Body {
    bool component = true;
    bool actor = true;  // the Actor component (control_combat_target's read list)
    uint8_t cct[kSize] = {};
    uint8_t actor_data[8] = {};
    uint32_t field() const {
        uint32_t v = 0;
        std::memcpy(&v, cct + kOff, 4);
        return v;
    }
    void set_field(uint32_t v) { std::memcpy(cct + kOff, &v, 4); }
};
std::map<KilnEntity, Body> g_bodies;  // creatures (with or without ControlCombatTarget)
std::set<KilnEntity> g_things;        // other entities (targets that are no creature: a player, a prop)

bool on_tick() { return g_tick; }
uintptr_t world() { return g_world; }
bool entity_exists(KilnEntity e) { return e && g_world && (g_bodies.count(e) || g_things.count(e)); }
void* component(KilnEntity e, uint32_t hash, uint32_t* size) {
    if (size) *size = 0;
    const auto it = g_bodies.find(e);
    if (!g_world || it == g_bodies.end()) return nullptr;
    if (hash == H::Actor && it->second.actor) {
        if (size) *size = sizeof it->second.actor_data;
        return it->second.actor_data;
    }
    if (hash != H::ControlTarget || !it->second.component) return nullptr;
    if (size) *size = kSize;
    return it->second.cct;
}
bool seh_read(const void* p, void* out, size_t n) {
    if (!p) return false;
    std::memcpy(out, p, n);
    return true;
}

// the build's reflection
bool g_refl_type = true;
uint8_t g_refl_bytes = 4;
int g_refl_asks = 0;
bool type_info(std::string_view qname, TypeInfo* out, std::string* err) {
    ++g_refl_asks;
    if (!g_refl_type || qname != "keen::ecs::ControlCombatTarget") {
        *err = "no such type";
        return false;
    }
    out->qname = std::string(qname);
    out->size = kSize;
    out->record = 1;
    return true;
}
bool resolve_path(const TypeInfo& t, std::string_view path, FieldRef* out, std::string* err) {
    if (t.qname != "keen::ecs::ControlCombatTarget" || path != "targetId") {
        *err = "no such field";
        return false;
    }
    out->offset = kOff;
    out->bytes = g_refl_bytes;
    out->kind = VKind::Int;
    return true;
}
}  // namespace kcr

namespace {
using namespace kcr;
int checks = 0, failures = 0;
#define CHECK(c)                                                     \
    do {                                                             \
        ++checks;                                                    \
        if (!(c)) {                                                  \
            ++failures;                                              \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c); \
        }                                                            \
    } while (0)

// ---- kiln.world and the game's emitter --------------------------------------------------------------------------------
uint32_t g_program_state = KILN_PROGRAM_ACTIVE;
KilnResult KILN_CALL program_info(KilnHandle, KilnWorldProgramInfo* out) {
    out->state = g_program_state;
    return KILN_OK;
}

struct Ev {
    KilnEntity attacker, target;
};
uint8_t g_pool[64][32];          // one event buffer per emit of a run (the game's buffer, 16-byte events)
int g_used = 0, g_emits = 0;     // buffers handed out / emits asked for in this run
std::set<int> g_fail_at;         // the emits of a run (0-based) that fail: a full event buffer
std::function<void()> g_during;  // runs at the first emit of a run: a command that lands while the program runs
std::vector<Ev> g_out;           // the events this step's command run sent
std::vector<Ev> g_last_step;     // what the game reads in the next step

KilnResult KILN_CALL gf_call(KilnOwner, uint32_t id, KilnCallFrame* f) {
    namespace gf = kiln::gate::functions;
    if (id == gf::gameplay::jobEventBuffer::kStableId) {
        gf::detail::write_ret<void*>(f, g_pool);
        return KILN_OK;
    }
    if (id == gf::gameplay::jobProgramId::kStableId) {
        gf::detail::write_ret<uint16_t>(f, 1u);
        return KILN_OK;
    }
    if (id == gf::gameplay::emitEvent::kStableId) {
        if (g_during) {
            auto run = std::move(g_during);
            g_during = nullptr;
            run();
        }
        if (g_fail_at.count(g_emits++)) return KILN_ERR_UNAVAILABLE;
        uint8_t* b = g_pool[g_used++];
        std::memset(b, 0, sizeof g_pool[0]);
        gf::detail::write_ret<void*>(f, b);
        return KILN_OK;
    }
    return KILN_ERR_UNAVAILABLE;  // programTime: no stamp
}

// The command program's run (cmd_each, once per step for a SYSTEM program); the events it sent go to g_out.
void kiln_run() {
    alignas(16) uint64_t iter[4] = {0, 0x1234, 0, 0};  // slot 1: the job of the RegisterControlledCombatTargetEvent slot
    g_used = g_emits = 0;
    cmd_each(nullptr, iter, 0, nullptr);
    for (int i = 0; i < g_used; ++i) {
        Ev e{};
        std::memcpy(&e.attacker, g_pool[i] + 8, 4);   // attackerId
        std::memcpy(&e.target, g_pool[i] + 0xC, 4);   // targetId
        g_out.push_back(e);
    }
    g_fail_at.clear();
}

// The game's control_combat_target: in the step after the events went out, the last one of each controller that has
// Actor and the component writes its targetId (docs/re/creatures.md 2.7). Kiln's run and the game's program run in either
// order.
void game_run(const std::vector<Ev>& events) {
    for (const Ev& e : events) {
        auto it = g_bodies.find(e.attacker);
        if (it != g_bodies.end() && it->second.component && it->second.actor) it->second.set_field(e.target);
    }
}
bool g_game_first = false;
void step() {
    const auto deliver = std::move(g_last_step);
    g_last_step.clear();
    g_out.clear();
    if (g_game_first) game_run(deliver);
    kiln_run();
    if (!g_game_first) game_run(deliver);
    g_last_step = g_out;
}

KilnCreatureControlTarget read(KilnEntity e, KilnResult* rc_out = nullptr) {
    KilnCreatureControlTarget o{};
    o.size = sizeof o;
    const KilnResult rc = program_control_target(e, &o);
    if (rc_out) *rc_out = rc;
    return o;
}
KilnResult control(KilnEntity e, KilnEntity target) {
    KilnCreatureCommand c{sizeof(KilnCreatureCommand), KILN_CREATURE_CMD_CONTROL, e, target, 0, 0};
    return program_command(&c);
}
bool holds(KilnEntity e, KilnEntity target, bool pending) {
    KilnResult rc = KILN_ERR_INTERNAL;
    const auto o = read(e, &rc);
    const uint32_t want = KILN_CREATURE_CT_HOLDS | (pending ? uint32_t{KILN_CREATURE_CT_PENDING} : 0u);
    if (rc != KILN_OK || o.target != target || o.flags != want) {
        std::printf("  read %u: rc %d, target %u, flags %u (want target %u, flags %u)\n", e, rc, o.target, o.flags, target, want);
        return false;
    }
    return true;
}

constexpr KilnEntity A = 100, B = 200, C = 300, D = 400, Villager = 500, Spawner = 600, Player = 7;

void reset() {
    std::lock_guard lock(g_mu);
    g_queue.clear();
    g_control.clear();
    g_control_offset = -1;
    g_control_logged = false;
    g_bodies.clear();
    g_things.clear();
    g_out.clear();
    g_last_step.clear();
    g_fail_at.clear();
    g_during = nullptr;
    g_program_state = KILN_PROGRAM_ACTIVE;
    g_tick = true;
    g_world = 0x3000;
    g_refl_type = true;
    g_refl_bytes = 4;
    g_bodies[A];
    g_bodies[B];
    g_bodies[C];
    g_bodies[D];
    g_bodies[Villager].component = false;  // no ControlCombatTarget (villagers, animals, a few enemy templates)
    g_bodies[Spawner].actor = false;       // the component but no Actor: the game's program never iterates it
    g_things.insert(Player);
}

// 1. A command reads back at once (pending) and stays the same answer while the game takes it over: pending until the
//    game's field names it (the step after the send), the game's field from then on; the record itself goes at the second
//    run after the send. Either order of the two programs inside a step.
void pending_then_applied(bool game_first) {
    reset();
    g_game_first = game_first;
    CHECK(read(A).target == 0 && read(A).flags == KILN_CREATURE_CT_HOLDS);  // nothing held: the field starts at 0
    CHECK(control(A, B) == KILN_OK);
    CHECK(holds(A, B, true));                         // the do reads back in the same tick
    CHECK(g_bodies[A].field() == 0);                  // the game has not seen it
    step();                                           // run 1: the event goes out
    CHECK(g_last_step.size() == 1 && g_last_step[0].attacker == A && g_last_step[0].target == B);
    CHECK(holds(A, B, true));
    step();                                           // the game reads it; Kiln's first run after the send
    CHECK(g_bodies[A].field() == B);
    CHECK(holds(A, B, false));                        // the game holds it: its own field answers, not Kiln's record
    {
        std::lock_guard lock(g_mu);
        CHECK(g_control.size() == 1 && g_control[A].sent && g_control[A].runs == 1);
    }
    step();                                           // the second run after the send: the record goes
    CHECK(holds(A, B, false));                        // the game's own field answers the same
    {
        std::lock_guard lock(g_mu);
        CHECK(g_control.empty());
    }
    // the creature's action changed: the game clears the field within a step; the read follows it
    g_bodies[A].set_field(0);
    CHECK(holds(A, 0, false));
}

// 2. ControlTarget(None) releases: it reads none at once (a pending release), and after the game wrote 0.
void release() {
    reset();
    g_bodies[A].set_field(B);  // held
    CHECK(holds(A, B, false));
    CHECK(control(A, 0) == KILN_OK);
    CHECK(holds(A, 0, true));  // not the old B, though the field still has it
    CHECK(g_bodies[A].field() == B);
    step();
    step();
    CHECK(g_bodies[A].field() == 0);
    step();
    CHECK(holds(A, 0, false));
}

// 3. A despawned target reads none: the game keeps its id until the controller's action changes, but it names nothing.
//    A dead target that is still there is answered (it exists).
void despawned_target() {
    reset();
    g_bodies[A].set_field(B);
    CHECK(holds(A, B, false));
    g_bodies.erase(B);  // B despawns
    const auto o = read(A);
    CHECK(o.target == 0 && o.flags == (KILN_CREATURE_CT_HOLDS | KILN_CREATURE_CT_GONE));
    CHECK(g_bodies[A].field() == B);  // the game's field is untouched: only the answer filters it
    // the same for a pending command whose target despawned before the game read it
    CHECK(control(C, D) == KILN_OK);
    g_bodies.erase(D);
    const auto p = read(C);
    CHECK(p.target == 0 && p.flags == (KILN_CREATURE_CT_HOLDS | KILN_CREATURE_CT_PENDING | KILN_CREATURE_CT_GONE));
    // a target that is no creature (a player) is answered like any entity
    g_bodies[A].set_field(Player);
    CHECK(holds(A, Player, false));
}

// 4. A creature without ControlCombatTarget: the command is accepted as before (a shipped call does not start refusing),
//    the game ignores it, and the read answers none, pending or not.
void without_the_component() {
    reset();
    CHECK(control(Villager, B) == KILN_OK);
    KilnResult rc = KILN_ERR_INTERNAL;
    auto o = read(Villager, &rc);
    CHECK(rc == KILN_OK && o.target == 0 && o.flags == 0);
    step();
    step();
    step();
    o = read(Villager, &rc);
    CHECK(rc == KILN_OK && o.target == 0 && o.flags == 0);

    // the component without Actor (a spawner): the game's program never iterates it, so the command is never pending there
    CHECK(control(Spawner, B) == KILN_OK);
    o = read(Spawner, &rc);
    CHECK(rc == KILN_OK && o.target == 0 && o.flags == 0);
    step();
    step();
    CHECK(g_bodies[Spawner].field() == 0);
    o = read(Spawner, &rc);
    CHECK(rc == KILN_OK && o.target == 0 && o.flags == 0);
}

// 4b. A command for the target the game already holds answers the game's field at once (not pending); a different target
//     is pending until the game's field names it, whatever it held before.
void field_already_names_it() {
    reset();
    g_bodies[A].set_field(B);  // held from an earlier command
    CHECK(control(A, B) == KILN_OK);
    CHECK(holds(A, B, false));
    CHECK(control(A, C) == KILN_OK);
    CHECK(holds(A, C, true));
    step();
    CHECK(holds(A, C, true));  // the event went out; the game takes it in the next step
    // the old hold ends before the game reads the new command (its action changed): still the command, pending
    g_bodies[A].set_field(0);
    CHECK(holds(A, C, true));
    step();
    CHECK(g_bodies[A].field() == C);
    CHECK(holds(A, C, false));
}

// 5. The last command of a creature wins, as the game's last event of a step does; a command whose event could not be sent
//    drops its record (the read falls back to the field); when the last of several fails, the record follows the last one
//    that went out (what the game applies).
void last_wins_and_failed_sends() {
    reset();
    CHECK(control(A, B) == KILN_OK && control(A, C) == KILN_OK);
    CHECK(holds(A, C, true));
    step();
    CHECK(g_last_step.size() == 2);
    step();
    CHECK(g_bodies[A].field() == C);
    CHECK(holds(A, C, false));
    step();
    CHECK(holds(A, C, false));

    reset();
    g_bodies[A].set_field(D);
    CHECK(control(A, B) == KILN_OK);
    g_fail_at = {0};
    g_logs.clear();
    step();  // the event buffer is full: the command is dropped (logged), and so is its record
    CHECK(g_last_step.empty());
    CHECK(holds(A, D, false));
    bool logged = false;
    for (const auto& l : g_logs) logged |= l.find("command 5 for 100 dropped") != std::string::npos;
    CHECK(logged);

    reset();
    CHECK(control(A, B) == KILN_OK && control(A, C) == KILN_OK);
    g_fail_at = {1};  // B goes out, C does not: the game will apply B
    step();
    CHECK(g_last_step.size() == 1 && g_last_step[0].target == B);
    CHECK(holds(A, B, true));  // the last event that went out, not the last command
    step();
    CHECK(g_bodies[A].field() == B);
    CHECK(holds(A, B, false));
    step();
    CHECK(holds(A, B, false));
}

// 6. A command that lands while the program runs (after it took the queue) keeps its own record: the run settles only
//    the commands it took.
void command_during_a_run() {
    reset();
    CHECK(control(A, B) == KILN_OK);
    g_during = [] { CHECK(control(A, C) == KILN_OK); };
    step();  // sends B; C waits in the queue
    CHECK(holds(A, C, true));
    {
        std::lock_guard lock(g_mu);
        CHECK(g_queue.size() == 1 && g_queue[0].target == C);
        CHECK(!g_control[A].sent);
    }
    step();  // the game applies B, Kiln sends C
    CHECK(g_bodies[A].field() == B);
    CHECK(holds(A, C, true));  // the newest command, not the field
    step();
    step();
    CHECK(g_bodies[A].field() == C);
    CHECK(holds(A, C, false));
}

// 7. A world start or stop drops every record (entity ids do not carry over); a command program kiln.world no longer
//    runs sends nothing, so its records are not answered.
void world_change_and_inactive_program() {
    reset();
    CHECK(control(A, B) == KILN_OK);
    KilnWorldEvent ev{};
    ev.size = sizeof ev;
    ev.kind = KILN_WORLD_SERVER;
    ev.event = KILN_WORLD_STOPPING;
    const int cleared = g_marks_cleared;
    marks_world_event(&ev, nullptr);
    CHECK(g_marks_cleared == cleared + 1);
    CHECK(holds(A, 0, false));
    {
        std::lock_guard lock(g_mu);
        CHECK(g_control.empty());
    }

    reset();
    CHECK(control(A, B) == KILN_OK);
    g_program_state = KILN_PROGRAM_FAULTED;  // kiln.world disabled it after a fault
    CHECK(holds(A, 0, false));  // the field, not a command that will never go out
    CHECK(control(A, C) == KILN_ERR_UNAVAILABLE);  // as before: no program, no command
    g_program_state = KILN_PROGRAM_ACTIVE;
    CHECK(holds(A, B, true));
}

// 8. The answers without a value: no server world (before a world loads, a joined client) and a missing creature are
//    NOT_FOUND; off the tick thread WRONG_THREAD; a short struct INVALID_ARGUMENT; a build whose reflection lacks the field
//    UNAVAILABLE (logged once, asked again on the next read); a larger caller struct keeps its size.
void answers_without_a_value() {
    reset();
    KilnResult rc = KILN_OK;
    g_world = 0;
    read(A, &rc);
    CHECK(rc == KILN_ERR_NOT_FOUND);
    g_world = 0x3000;
    read(999, &rc);
    CHECK(rc == KILN_ERR_NOT_FOUND);
    read(0, &rc);
    CHECK(rc == KILN_ERR_NOT_FOUND);
    g_tick = false;
    read(A, &rc);
    CHECK(rc == KILN_ERR_WRONG_THREAD);
    g_tick = true;
    CHECK(program_control_target(A, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    KilnCreatureControlTarget small{};
    small.size = 8;
    CHECK(program_control_target(A, &small) == KILN_ERR_INVALID_ARGUMENT);

    g_refl_type = false;
    g_logs.clear();
    read(A, &rc);
    CHECK(rc == KILN_ERR_UNAVAILABLE);
    read(A, &rc);
    CHECK(rc == KILN_ERR_UNAVAILABLE);
    int lines = 0;
    for (const auto& l : g_logs) lines += l.find("no ControlCombatTarget.targetId") != std::string::npos;
    CHECK(lines == 1);
    g_refl_type = true;  // the reflection answers now
    g_bodies[A].set_field(B);
    CHECK(holds(A, B, false));
    const int asks = g_refl_asks;
    CHECK(holds(A, B, false));
    CHECK(g_refl_asks == asks);  // resolved once, then kept

    reset();
    g_refl_bytes = 8;  // not an entity id: refused, never read as one
    read(A, &rc);
    CHECK(rc == KILN_ERR_UNAVAILABLE);

    reset();
    struct Bigger {
        KilnCreatureControlTarget t;
        uint32_t more[4];
    } big{};
    big.t.size = sizeof big;
    g_bodies[A].set_field(B);
    CHECK(program_control_target(A, &big.t) == KILN_OK && big.t.size == sizeof big && big.t.target == B);
}
}  // namespace

int main() {
    KilnGateFunctionsApi gf_api{};
    gf_api.header = {sizeof gf_api, KILN_GATE_FUNCTIONS_VERSION};
    gf_api.call = &gf_call;
    kiln::gate::functions::bind(&gf_api);
    static KilnWorldApi w{};
    w.header.size = sizeof w;
    w.program_info = &program_info;
    W = &w;
    g_cmd_prog = 1;
    g_cmd_ok = true;
    g_ev_slot[EV_CONTROL] = 1;
    g_ev_hash[EV_CONTROL] = ecs_hash(kEvents[EV_CONTROL]);
    static_assert(ecs_hash("ControlCombatTarget") == 0x28766a21u, "the component's type hash (CONTROL-TARGET.md)");

    pending_then_applied(false);
    pending_then_applied(true);
    release();
    despawned_target();
    without_the_component();
    field_already_names_it();
    last_wins_and_failed_sends();
    command_during_a_run();
    world_change_and_inactive_program();
    answers_without_a_value();

    std::printf("kiln.creatures control_target: %d checks, %d failed\n", checks, failures);
    return failures ? 1 : 0;
}
