// SPDX-License-Identifier: MIT
// gate: binder creatureState (kiln.creatures' commands and marks as ECS programs, the binder's own write path)
// kiln.creatures: commands and replication-mark ECS programs registered through kiln.world.
//  - kiln_creatures (SYSTEM): sends queued commands as the game's own events with the game's emitter (the same path
//    kiln.gameplay's inject uses): AddThreatTargetEvent (enemy_threat_events), StartGuardingEvent /
//    StopGuardingEvent (enemy01), RestoreEnemyHealthEvent (enemy01_pre_update), RegisterControlledCombatTargetEvent
//    (control_combat_target). Delivered to their readers in the next sim step (docs/re/gameplay.md 1).
//  - control_target (since 1.0): what a creature holds through RegisterControlledCombatTargetEvent, the game's own
//    ControlCombatTarget.targetId (by reflection, as creatures.cpp's inspect reads SelectedTargets), with a pending record
//    of a command the game has not read yet, so the do reads back in the same tick (docs/re/creatures.md 2.7).
//  - kiln_creatures_marks* (raw): one program per component Kiln wrote on the tick thread, marking it as written
//    (MarkWritten) so the engine replicates and saves it like a game write. Each iterates only with pending marks of
//    its own component; a single write slot cannot disagree with any world's engine type-index order.
#include <algorithm>
#include <cstdio>

#include "game_functions/gameplay.g.h"
#include "internal.h"
#include "services/kiln_world.h"

namespace kcr {

namespace {

const KilnWorldApi* W = nullptr;
KilnHandle g_cmd_prog = 0;
bool g_cmd_ok = false;

enum { EV_THREAT, EV_CONTROL, EV_RESTORE, EV_START_GUARD, EV_STOP_GUARD, EV_NPC, EV_COUNT };
const char* const kEvents[EV_COUNT] = {"AddThreatTargetEvent", "RegisterControlledCombatTargetEvent",
                                       "RestoreEnemyHealthEvent", "StartGuardingEvent", "StopGuardingEvent",
                                       "NpcCommandEvent"};
const uint32_t kEventSize[EV_COUNT] = {24, 16, 24, 16, 16, 72};  // reflection sizes (docs/re/creatures.md 2.5)
int32_t g_ev_slot[EV_COUNT] = {-1, -1, -1, -1, -1, -1};
uint32_t g_ev_hash[EV_COUNT] = {};

std::mutex g_mu;
std::vector<KilnCreatureCommand> g_queue;
std::vector<KilnNpcCommand> g_npc_queue;
bool g_queue_warned = false, g_npc_queue_warned = false;
constexpr size_t kTestedQueue = 256;
std::atomic<uint64_t> g_sent{0}, g_marked{0}, g_mark_runs{0};
std::atomic<int> g_mark_logs{0};

// A creature's KILN_CREATURE_CMD_CONTROL that the game has not read yet (control_target answers it while the game's field
// names another target). Queued: the command waits in g_queue; sent: its event went out in a run of cmd_each and
// control_combat_target reads it in the next step (the game delivers a step's events before the next step's programs,
// docs/re/gameplay.md 1). Dropped when its event could not be sent, at the second run after the send (one step later
// than the game's read, so the order of the two programs inside that step does not matter), and at a server world's
// start or stop. The last command of a creature wins, as the game's last event of a step does. Guarded by g_mu.
struct ControlPending {
    KilnEntity target = 0;
    uint64_t seq = 0;   // g_control_seq at the command: a run settles only the commands queued before it took the queue
    uint32_t runs = 0;  // cmd_each runs since the send
    bool sent = false;
};
std::unordered_map<KilnEntity, ControlPending> g_control;
uint64_t g_control_seq = 0;
// ControlCombatTarget.targetId's offset by the running game's reflection (refl.cpp's type_info, the creatures.reflection
// feature); -1 until it resolves (asked again on each read, logged once). Tick thread only.
int64_t g_control_offset = -1;
bool g_control_logged = false;

// Called with g_mu held at the start of each run: a sent command's record goes at the second run after its send.
void control_age() {
    for (auto it = g_control.begin(); it != g_control.end();)
        it = it->second.sent && ++it->second.runs >= 2 ? g_control.erase(it) : std::next(it);
}

// Called with g_mu held after a run sent its control commands: `sent` = the last event of each creature that went out (the
// game applies that one). A record queued before the run took the queue (seq <= batch) is now sent, with that target, or
// dropped when none of its creature's events went out; a newer command's record stays queued.
void control_settle(uint64_t batch, const std::unordered_map<KilnEntity, KilnEntity>& sent) {
    for (auto it = g_control.begin(); it != g_control.end();) {
        ControlPending& p = it->second;
        if (p.sent || p.seq > batch) {
            ++it;
            continue;
        }
        const auto s = sent.find(it->first);
        if (s == sent.end()) {
            it = g_control.erase(it);
            continue;
        }
        p.target = s->second;
        p.sent = true;
        p.runs = 0;
        ++it;
    }
}

struct MarkName {
    uint32_t bit;
    const char* name;
    const char* program;
};
const MarkName kMarks[] = {
    {MK_FACTION, "Faction", "kiln_creatures_marks"},
    {MK_SCALE, "ScaleComponent", "kiln_creatures_marks_scale"},
    {MK_TRANSFORM, "CurrentTransform", "kiln_creatures_marks_transform"},
    {MK_LEVEL, "Level", "kiln_creatures_marks_level"},
    {MK_XP, "ExperienceSource", "kiln_creatures_marks_xp"},
    {MK_LOOT, "RandomLoot", "kiln_creatures_marks_loot"},
    {MK_LOOT_SLOTS, "RandomLootSlotCount", "kiln_creatures_marks_loot_slots"},
    {MK_RESIST, "DamageSusceptibility", "kiln_creatures_marks_resist"},
    {MK_DAMAGE, "DamageMod", "kiln_creatures_marks_damage"},
    {MK_MOVEMENT, "Movement", "kiln_creatures_marks_movement"},
    {MK_AI, "DynamicEnemy01BehaviorState", "kiln_creatures_marks_ai"},
    {MK_AGGRO, "DynamicAggro", "kiln_creatures_marks_aggro"},
    {MK_TARGETS, "SelectedTargets", "kiln_creatures_marks_targets"},
};
constexpr size_t kMarkCount = sizeof kMarks / sizeof kMarks[0];
// kiln.world hands raw slots out by name before any world exists; each world then validates them against its registry's
// type indices (layout.h). No cross-build ordering is promised. One required write per program always agrees and also
// marks entities without Faction. These process-lifetime records are immutable once on_ready publishes the programs.
struct MarkProg {
    const MarkName* mark = nullptr;
    KilnHandle handle = 0;
    bool ok = false;
    int32_t slot = -1;
    std::atomic<bool> first{true};
};
MarkProg g_mark_programs[kMarkCount];

bool emit(KilnProgramCtx* ctx, const uint64_t* iter, int which, uint8_t** out) {
    namespace gf = kiln::gate::functions;
    *out = nullptr;
    if (g_ev_slot[which] < 0) return false;
    void* job = reinterpret_cast<void*>(iter[g_ev_slot[which]]);
    if (!job) return false;
    const auto buf = gf::gameplay::jobEventBuffer::call(g_owner, job);
    const auto pid = gf::gameplay::jobProgramId::call(g_owner, job);
    if (!buf.ok() || !buf.value || !pid.ok()) return false;
    const auto res = gf::gameplay::emitEvent::call(g_owner, buf.value, g_ev_hash[which], kEventSize[which], pid.value);
    if (!res.ok() || !res.value) return false;
    auto* e = static_cast<uint8_t*>(res.value);
    int64_t now = 0;
    (void)gf::gameplay::programTime::call(g_owner, ctx, &now);
    std::memcpy(e, &now, 8);  // GameEvent.timeStamp
    *out = e;
    return true;
}

// NpcCommandEvent {Time timeStamp, type +8, npcId +0xc, WorldTransform target +0x10 (position 32.32 fixed, quaternion
// +0x28, scale +0x38)}: the same fill as the game's summon path (server 0x447e6 area, docs/re/creatures.md 7.6).
void send_npc_commands(KilnProgramCtx* ctx, uint64_t* iter) {
    std::vector<KilnNpcCommand> q;
    {
        std::lock_guard lock(g_mu);
        if (g_npc_queue.empty()) return;
        q.swap(g_npc_queue);
    }
    for (const auto& c : q) {
        uint8_t* e = nullptr;
        if (!emit(ctx, iter, EV_NPC, &e)) {
            KC_W("npc command %u for 0x%08x dropped: the event buffer is full or the program lacks its slot", c.type, c.npc_id);
            continue;
        }
        e[8] = static_cast<uint8_t>(c.type);
        std::memcpy(e + 0xC, &c.npc_id, 4);
        const auto fixed = [](double m) { return static_cast<int64_t>(m * 4294967296.0); };
        const int64_t pos[3] = {fixed(c.position.x), fixed(c.position.y), fixed(c.position.z)};
        std::memcpy(e + 0x10, pos, 24);
        float rot[4] = {c.rotation[0], c.rotation[1], c.rotation[2], c.rotation[3]};
        if (rot[0] == 0 && rot[1] == 0 && rot[2] == 0 && rot[3] == 0) rot[3] = 1;
        std::memcpy(e + 0x28, rot, 16);
        const float scale[3] = {1, 1, 1};
        std::memcpy(e + 0x38, scale, 12);
        g_sent.fetch_add(1, std::memory_order_relaxed);
    }
}

void KILN_CALL cmd_each(KilnProgramCtx* ctx, uint64_t* iter, KilnEntity, void*) {
    send_npc_commands(ctx, iter);
    motion_emit([&](const KilnNpcCommand& c) {
        uint8_t* e=nullptr; if (!emit(ctx,iter,EV_NPC,&e)) return false;
        e[8]=static_cast<uint8_t>(c.type); std::memcpy(e+0xc,&c.npc_id,4);
        const int64_t pos[3]={m_to_fixed(c.position.x),m_to_fixed(c.position.y),m_to_fixed(c.position.z)};
        std::memcpy(e+0x10,pos,24); std::memcpy(e+0x28,c.rotation,16);
        const float scale[3]={1,1,1}; std::memcpy(e+0x38,scale,12); ++g_sent; return true;
    });
    std::vector<KilnCreatureCommand> q;
    uint64_t batch = 0;
    {
        std::lock_guard lock(g_mu);
        control_age();
        if (g_queue.empty()) return;
        q.swap(g_queue);
        batch = g_control_seq;
    }
    std::unordered_map<KilnEntity, KilnEntity> controlled;  // CMD_CONTROL: the last event sent per creature in this run
    bool control = false;
    for (const auto& c : q) {
        uint8_t* e = nullptr;
        switch (c.kind) {
            case KILN_CREATURE_CMD_ATTACK:
                if (!emit(ctx, iter, EV_THREAT, &e)) break;
                std::memcpy(e + 0x8, &c.entity, 4);   // attackerId
                std::memcpy(e + 0xC, &c.target, 4);   // targetId
                std::memcpy(e + 0x10, &c.value, 4);   // threatValue
                std::memcpy(e + 0x14, &c.pool, 4);    // threatPoolId
                break;
            case KILN_CREATURE_CMD_CONTROL:
                control = true;
                if (!emit(ctx, iter, EV_CONTROL, &e)) break;
                std::memcpy(e + 0x8, &c.entity, 4);   // attackerId: the controller
                std::memcpy(e + 0xC, &c.target, 4);   // targetId
                controlled[c.entity] = c.target;
                break;
            case KILN_CREATURE_CMD_HEAL: {
                if (!emit(ctx, iter, EV_RESTORE, &e)) break;
                std::memcpy(e + 0x8, &c.entity, 4);   // enemyId
                const int64_t ns = static_cast<int64_t>(static_cast<double>(c.value) * 1e9);
                std::memcpy(e + 0x10, &ns, 8);        // duration
                break;
            }
            case KILN_CREATURE_CMD_GUARD:
            case KILN_CREATURE_CMD_STOP_GUARD:
                if (!emit(ctx, iter, c.kind == KILN_CREATURE_CMD_GUARD ? EV_START_GUARD : EV_STOP_GUARD, &e)) break;
                std::memcpy(e + 0x8, &c.entity, 4);   // guardingEntityId
                std::memcpy(e + 0xC, &c.target, 4);   // guardedEntityId
                break;
            default: break;
        }
        if (e) g_sent.fetch_add(1, std::memory_order_relaxed);
        else KC_W("command %u for %u dropped: the event buffer is full or the program lacks its slot", c.kind, c.entity);
    }
    if (control) {
        std::lock_guard lock(g_mu);
        control_settle(batch, controlled);
    }
}

void KILN_CALL mark_update(KilnProgramCtx* ctx, void* user) {
    MarkProg& P = *static_cast<MarkProg*>(user);
    if (!P.ok) return;
    if (P.first.exchange(false)) KC_I("marks: program %s runs", P.mark->program);
    if (!marks_pending()) return;  // nothing to mark: no iteration at all (allowed in raw mode)
    std::unordered_map<KilnEntity, uint32_t> todo;
    mark_snapshot(&todo);
    for (auto it = todo.begin(); it != todo.end();) it = (it->second & P.mark->bit) ? std::next(it) : todo.erase(it);
    if (todo.empty()) return;
    std::vector<KilnEntity> done;
    alignas(16) uint64_t iter[7];  // ctx + one six-qword write record, unchanged across worlds
    constexpr uint32_t size = sizeof iter;
    const KilnResult br = W->iter_begin(ctx, iter, size);
    g_mark_runs.fetch_add(1, std::memory_order_relaxed);
    if (br != KILN_OK) {
        if (g_mark_logs.fetch_add(1) < 3) KC_W("marks: iter_begin failed (%d, size %u)", br, size);
        return;
    }
    size_t left = todo.size(), seen = 0, absent = 0, untracked = 0;
    const uint64_t before = g_marked.load();
    while (W->iter_next(ctx, iter, size)) {
        ++seen;
        if (!left) continue;  // must still run to the end of the slice
        const KilnEntity e = W->current_entity(ctx);
        auto it = todo.find(e);
        if (it == todo.end()) continue;
        --left;
        done.push_back(e);
        if (!iter[P.slot]) {
            ++absent;
            continue;
        }
        if (!iter[P.slot + 5]) {  // no change tracker in the write record: MarkWritten would not run
            ++untracked;
            continue;
        }
        W->mark_written(ctx, &iter[P.slot]);
        g_marked.fetch_add(1, std::memory_order_relaxed);
    }
    if (!done.empty()) mark_done(done, P.mark->bit);
    if (!done.empty() && g_mark_logs.fetch_add(1) < 3)
        KC_I("marks: %s: %zu entity(ies) to mark, %zu iterated, %zu not found, %llu component(s) marked, %zu absent, %zu "
             "without a tracker",
             P.mark->program, todo.size(), seen, left, static_cast<unsigned long long>(g_marked.load() - before), absent, untracked);
}

// A server world starts or stops: what is pending names its entities, and none of it may reach the next world. STARTED is
// available even when the core cannot observe STOPPING.
void KILN_CALL world_event(const KilnWorldEvent* e, void*) {
    if (!e || e->kind != KILN_WORLD_SERVER || (e->event != KILN_WORLD_STARTED && e->event != KILN_WORLD_STOPPING)) return;
    marks_clear();
    // the commands queued in the world's last tick (since 0.2.0-dev.33.24: they were sent in the next world's first step,
    // with entity ids of the old one; one point oh's ControlTarget review)
    std::lock_guard lock(g_mu);
    g_queue.clear();
    g_npc_queue.clear();
    g_queue_warned = false;
    g_npc_queue_warned = false;
    g_control.clear();  // ControlTarget's pending records (since 1.0): entity ids must not carry to the next world
}

// ControlCombatTarget.targetId's offset in the running game (g_control_offset), or -1 (logged once).
int64_t control_offset() {
    if (g_control_offset >= 0) return g_control_offset;
    TypeInfo ti;
    std::string err;
    FieldRef f;
    if (type_info("keen::ecs::ControlCombatTarget", &ti, &err) && resolve_path(ti, "targetId", &f, &err)) {
        if (f.bytes == 4) return g_control_offset = f.offset;
        err = "targetId is " + std::to_string(f.bytes) + " bytes, not an entity id";
    }
    if (!g_control_logged) {
        g_control_logged = true;
        KC_W("control_target: this build's reflection has no ControlCombatTarget.targetId (%s): CreatureRef.ControlledTarget "
             "is unavailable", err.empty() ? "no reason given" : err.c_str());
    }
    return -1;
}

}  // namespace

void program_register(const void* api) {
    W = static_cast<const KilnWorldApi*>(api);
    if (!W || W->header.size < sizeof(KilnWorldApi)) {
        W = nullptr;
        KC_W("kiln.world is unavailable: commands and replication marks are off");
        return;
    }
    KilnHandle lifecycle = 0;
    if (g_api->size < offsetof(KilnApi, subscribe_world) + sizeof(g_api->subscribe_world) || !g_api->subscribe_world ||
        g_api->subscribe_world(g_owner, &world_event, nullptr, &lifecycle) != KILN_OK)
        KC_W("world lifecycle unavailable: pending marks can only expire, and commands queued as a world stops go out in the next");
    // Villager.SetHome (since 0.2.0-dev.31.33, Living Legends #26): a villager's home is ActiveNpcStateSaved.spawnPosition,
    // saved with the world, so Kiln.Creatures changes it with a tracked write under this service's own name. A service has
    // no manifest: it declares here, in on_ready, before the first server world registers its programs.
    if (W->write_declare) {
        const KilnStr home = kstr("ActiveNpcStateSaved");
        const KilnResult rc = W->write_declare(g_owner, kstr(KILN_CREATURES_SERVICE), &home, 1);
        if (rc == KILN_OK) KC_I("tracked writes of ActiveNpcStateSaved declared (Villager.SetHome)");
        else KC_W("tracked writes of ActiveNpcStateSaved not declared (%d): Villager.SetHome is off", static_cast<int>(rc));
        // Animals (since 0.2.0-dev.32.37, kiln#257): the tamed animals' bed and feeder links and their search memory
        // (Animals.Reset, AssignBed, UnassignBed, SetHome in Kiln.Creatures; docs/kiln/services/animals.md). A list of
        // its own, so a build without one of these types leaves Villager.SetHome declared.
        const KilnStr animals[] = {kstr("DynamicAnimal"), kstr("NpcCommon"), kstr("DynamicAnimalTarget"), kstr("AnimalSaved")};
        const KilnResult ra = W->write_declare(g_owner, kstr(KILN_CREATURES_SERVICE), animals, 4);
        if (ra == KILN_OK) KC_I("tracked writes of DynamicAnimal, NpcCommon, DynamicAnimalTarget, AnimalSaved declared (Animals)");
        else KC_W("tracked writes of the animals' components not declared (%d): Animals' writes are off", static_cast<int>(ra));
    }
    // commands
    if (F.commands) {
        KilnStr out[EV_COUNT];
        for (int i = 0; i < EV_COUNT; ++i) {
            out[i] = kstr(kEvents[i]);
            g_ev_hash[i] = ecs_hash(kEvents[i]);
        }
        KilnProgramDesc d{};
        d.size = sizeof d;
        d.flags = KILN_PROGRAM_SYSTEM | KILN_PROGRAM_HOST_ONLY;
        d.name = kstr("kiln_creatures");
        d.each = &cmd_each;
        d.events_out = KilnNames{out, EV_COUNT, 0};
        if (W->register_program(g_owner, &d, &g_cmd_prog) == KILN_OK) {
            bool all = true;
            for (int i = 0; i < EV_COUNT; ++i) {
                g_ev_slot[i] = W->program_slot(g_cmd_prog, KILN_SLOT_EVENT_OUT, out[i]);
                all &= g_ev_slot[i] >= 0;
            }
            g_cmd_ok = all;
            KC_I("program kiln_creatures accepted (event-out slots %d %d %d %d %d %d, program time %s)", g_ev_slot[0],
                 g_ev_slot[1], g_ev_slot[2], g_ev_slot[3], g_ev_slot[4], g_ev_slot[5],
                 kiln::gate::functions::gameplay::programTime::is_resolved() ? "yes" : "no");
        } else {
            KC_W("program kiln_creatures was refused by kiln.world: commands are off");
        }
    }
    // replication marks
    for (size_t k = 0; k < kMarkCount; ++k) {
        MarkProg& P = g_mark_programs[k];
        P.mark = &kMarks[k];
        KilnStr name = kstr(P.mark->name);
        KilnProgramDesc d{};
        d.size = sizeof d;
        d.flags = KILN_PROGRAM_HOST_ONLY;
        d.name = kstr(P.mark->program);
        d.update = &mark_update;
        d.user = &P;
        d.write = KilnNames{&name, 1, 0};
        if (W->register_program(g_owner, &d, &P.handle) == KILN_OK) {
            P.slot = W->program_slot(P.handle, KILN_SLOT_WRITE, name);
            P.ok = P.slot >= 0;
            KC_I("program %s accepted (1 write slot%s)", P.mark->program, P.ok ? "" : ", missing");
        } else {
            KC_W("program %s was refused by kiln.world: Kiln's writes of %s replicate only where the game "
                 "copies them itself (Level -> NetworkLevel)", P.mark->program, P.mark->name);
        }
    }
}

namespace {
bool active(KilnHandle h, bool ok) {
    if (!ok || !W) return false;
    KilnProgramInfo info{};
    info.size = sizeof info;
    return W->program_info(h, &info) == KILN_OK && info.state == KILN_PROGRAM_ACTIVE;
}
}  // namespace

bool program_commands_active() { return active(g_cmd_prog, g_cmd_ok); }
bool program_marks_active() {
    for (const MarkProg& P : g_mark_programs)
        if (!active(P.handle, P.ok)) return false;
    return true;
}
uint64_t program_commands_sent() { return g_sent.load(); }
uint64_t program_marks_written() { return g_marked.load(); }

KilnResult program_command(const KilnCreatureCommand* c) {
    if (!c || c->size < sizeof(KilnCreatureCommand) || c->kind < KILN_CREATURE_CMD_ATTACK ||
        c->kind > KILN_CREATURE_CMD_CONTROL || !c->entity)
        return KILN_ERR_INVALID_ARGUMENT;
    if (!program_commands_active()) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lock(g_mu);
    g_queue.push_back(*c);
    if (g_queue.size() > kTestedQueue && !g_queue_warned) {
        g_queue_warned = true;
        KC_W("creature command queue exceeded the tested %zu commands in one step (%zu queued); the game's own event buffer may drop excess commands",
             kTestedQueue, g_queue.size());
    }
    if (c->kind == KILN_CREATURE_CMD_CONTROL) g_control[c->entity] = ControlPending{c->target, ++g_control_seq, 0, false};
    return KILN_OK;
}

KilnResult KILN_CALL program_control_target(KilnEntity e, KilnCreatureControlTarget* out) {
    if (!out || out->size < sizeof(KilnCreatureControlTarget)) return KILN_ERR_INVALID_ARGUMENT;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!world() || !entity_exists(e)) return KILN_ERR_NOT_FOUND;  // no server world here: a joined client reads none
    const int64_t off = control_offset();
    if (off < 0) return KILN_ERR_UNAVAILABLE;
    KilnCreatureControlTarget r{};
    r.size = sizeof r;
    uint32_t n = 0, actor = 0;
    // control_combat_target iterates only entities with Actor and ControlCombatTarget (its read and write lists): the game
    // ignores the command on any other creature, and so does this read: no pending answer there
    auto* c = static_cast<uint8_t*>(component(e, H::ControlTarget, &n));
    if (c && component(e, H::Actor, &actor)) {
        if (static_cast<uint64_t>(off) + 4 > n) return KILN_ERR_UNAVAILABLE;
        r.flags |= KILN_CREATURE_CT_HOLDS;
        if (!seh_read(c + off, &r.target, 4)) return KILN_ERR_UNAVAILABLE;
        // a command the game's field does not show yet answers instead of the field; once the field names the same target
        // the game holds it (it takes and holds an event's target in the same pass), so the field answers, not pending
        if (program_commands_active()) {  // a program kiln.world stopped sends nothing: its records would never settle
            std::lock_guard lock(g_mu);
            if (const auto it = g_control.find(e); it != g_control.end() && it->second.target != r.target) {
                r.target = it->second.target;
                r.flags |= KILN_CREATURE_CT_PENDING;
            }
        }
        // the game keeps a despawned target's id until the controller's action changes: it names nothing (or, later, another
        // entity that took the id), so it reads none
        if (r.target && !entity_exists(r.target)) {
            r.target = 0;
            r.flags |= KILN_CREATURE_CT_GONE;
        }
    }
    const uint32_t keep = out->size;
    std::memcpy(out, &r, std::min<size_t>(keep, sizeof r));
    out->size = keep;
    return KILN_OK;
}

void program_drop_pending_guard(KilnEntity e, KilnEntity target) {
    std::lock_guard lock(g_mu);
    std::erase_if(g_queue, [e, target](const KilnCreatureCommand& c) {
        return c.kind == KILN_CREATURE_CMD_GUARD && c.entity == e && (target == 0 || c.target == target);
    });
}

KilnResult KILN_CALL program_npc_command(const KilnNpcCommand* c) {
    if (!c || c->size < sizeof(KilnNpcCommand) || c->type > KILN_NPC_CMD_GOTO || !c->npc_id) return KILN_ERR_INVALID_ARGUMENT;
    if (!program_commands_active()) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lock(g_mu);
    g_npc_queue.push_back(*c);
    if (g_npc_queue.size() > kTestedQueue && !g_npc_queue_warned) {
        g_npc_queue_warned = true;
        KC_W("NPC command queue exceeded the tested %zu commands in one step (%zu queued); the game's own event buffer may drop excess commands",
             kTestedQueue, g_npc_queue.size());
    }
    return KILN_OK;
}

}  // namespace kcr
