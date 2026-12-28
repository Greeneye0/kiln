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
#include <cmath>
#include <cstdio>

#include "game_functions/gameplay.g.h"
#include "internal.h"
#include "services/kiln_world.h"

namespace kcr {

namespace {

const KilnWorldApi* W = nullptr;
KilnHandle g_cmd_prog = 0;
bool g_cmd_ok = false;
KilnHandle g_noise_prog = 0;
bool g_noise_ok = false;
int32_t g_noise_slot = -1;
uint32_t g_noise_hash = 0;
std::atomic<bool> g_noise_pending{false};
KilnHandle g_take_off_prog = 0;
int32_t g_take_off_slot = -1;
std::atomic<bool> g_take_off_pending{false};

enum { EV_THREAT, EV_CONTROL, EV_RESTORE, EV_START_GUARD, EV_STOP_GUARD, EV_NPC, EV_COUNT };
const char* const kEvents[EV_COUNT] = {"AddThreatTargetEvent", "RegisterControlledCombatTargetEvent",
                                       "RestoreEnemyHealthEvent", "StartGuardingEvent", "StopGuardingEvent",
                                       "NpcCommandEvent"};
const uint32_t kEventSize[EV_COUNT] = {24, 16, 24, 16, 16, 72};  // reflection sizes
constexpr const char* kNoiseEventName = "NoiseEvent";
static_assert(ecs_hash("NoiseEvent") == 0xd079d101u);
constexpr const char* kTakeOffEventName = "StartFlyingEvent";
int32_t g_ev_slot[EV_COUNT] = {-1, -1, -1, -1, -1, -1};
uint32_t g_ev_hash[EV_COUNT] = {};

struct NoiseLayout {
    bool ok = false;
    uint32_t event_size = 0;
    uint32_t off_sender = 0, off_tags = 0, tags_bytes = 0, off_pos = 0, off_range = 0, off_awareness = 0, off_flags = 0;
    uint8_t sneaking_mask = 0;
    bool has_etc = false;
    uint32_t etc_tags_off = 0;
};

struct LastNoiseLayout {
    bool ok = false;
    uint32_t off_last_pos = 0, off_react_pos = 0, off_noise_entity = 0, off_susp_type = 0, off_susp_time = 0;
    uint8_t noise_event_type = 0;
};

struct NoiseCmd {
    KilnEntity source = 0;
    float pos[3] = {};
    float range = 0.0f;
    float awareness = 0.0f;
    uint8_t flags = 0;
    uint32_t tags_len = 0;
    uint8_t tags[256] = {};
};

std::mutex g_mu;
std::vector<KilnCreatureCommand> g_queue;
std::vector<KilnNpcCommand> g_npc_queue;
std::vector<NoiseCmd> g_noise_queue;
std::vector<KilnEntity> g_take_off_queue;
uint32_t g_take_off_size = 0, g_take_off_target = 0;  // StartFlyingEvent by reflection; size 0: not resolved
bool g_take_off_tried = false;
NoiseLayout g_noise_layout;
bool g_noise_logged = false;
LastNoiseLayout g_last_noise_layout;
bool g_last_noise_logged = false;
bool g_queue_warned = false, g_npc_queue_warned = false, g_noise_queue_warned = false;
bool g_noise_range_warned = false, g_noise_awareness_warned = false;
constexpr size_t kTestedQueue = 256;
constexpr float kTestedNoiseRange = 50.0f;       // game data max: OnDestroy.noiseRange 50 m (walk/sprint 3-25 m, sequence 3-7 m)
constexpr float kTestedNoiseAwareness = 1.0f;    // full awareness bar (game data NoiseEvent awareness 0.02-0.2, default 0.1)
constexpr double kMaxNoiseCoord = 1e6;           // safe float32 + ProcessNoiseEvents fixed-point (cvttss2si) coordinate bound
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

bool emit_slot(KilnProgramCtx* ctx, const uint64_t* iter, int32_t slot, uint32_t hash, uint32_t event_size, uint8_t** out) {
    namespace gf = kiln::gate::functions;
    *out = nullptr;
    if (slot < 0 || event_size < 8) return false;
    void* job = reinterpret_cast<void*>(iter[slot]);
    if (!job) return false;
    const auto buf = gf::gameplay::jobEventBuffer::call(g_owner, job);
    const auto pid = gf::gameplay::jobProgramId::call(g_owner, job);
    if (!buf.ok() || !buf.value || !pid.ok()) return false;
    const auto res = gf::gameplay::emitEvent::call(g_owner, buf.value, hash, event_size, pid.value);
    if (!res.ok() || !res.value) return false;
    auto* e = static_cast<uint8_t*>(res.value);
    int64_t now = 0;
    (void)gf::gameplay::programTime::call(g_owner, ctx, &now);
    std::memcpy(e, &now, 8);  // GameEvent.timeStamp
    *out = e;
    return true;
}

bool emit(KilnProgramCtx* ctx, const uint64_t* iter, int which, uint8_t** out) {
    return emit_slot(ctx, iter, g_ev_slot[which], g_ev_hash[which], kEventSize[which], out);
}

void KILN_CALL noise_each(KilnProgramCtx* ctx, uint64_t* iter, KilnEntity, void*) {
    if (!g_noise_pending.load(std::memory_order_acquire)) return;
    std::vector<NoiseCmd> q;
    NoiseLayout layout;
    {
        std::lock_guard lock(g_mu);
        if (g_noise_queue.empty()) {
            g_noise_pending.store(false, std::memory_order_release);
            return;
        }
        q.swap(g_noise_queue);
        g_noise_pending.store(false, std::memory_order_release);
        layout = g_noise_layout;
    }
    if (!layout.ok || layout.event_size < 8) return;
    for (const auto& n : q) {
        uint8_t* e = nullptr;
        if (!emit_slot(ctx, iter, g_noise_slot, g_noise_hash, layout.event_size, &e)) {
            KC_W("noise at (%.1f, %.1f, %.1f) range %.1f dropped: the event buffer is full or the program lacks its slot",
                 n.pos[0], n.pos[1], n.pos[2], n.range);
            continue;
        }
        if (layout.event_size > 8) std::memset(e + 8, 0, layout.event_size - 8);
        std::memcpy(e + layout.off_sender, &n.source, 4);
        if (n.tags_len > 0 && layout.tags_bytes > 0) {
            const uint32_t copy = std::min({n.tags_len, layout.tags_bytes, static_cast<uint32_t>(sizeof n.tags)});
            std::memcpy(e + layout.off_tags, n.tags, copy);
        }
        std::memcpy(e + layout.off_pos, n.pos, 12);
        std::memcpy(e + layout.off_range, &n.range, 4);
        std::memcpy(e + layout.off_awareness, &n.awareness, 4);
        e[layout.off_flags] = n.flags;
        g_sent.fetch_add(1, std::memory_order_relaxed);
    }
}

// StartFlyingEvent {Time timeStamp, targetId}: what enemy01 sends a flyer on the ground when it enters Circling.
void KILN_CALL take_off_each(KilnProgramCtx* ctx, uint64_t* iter, KilnEntity, void*) {
    if (!g_take_off_pending.load(std::memory_order_acquire)) return;
    std::vector<KilnEntity> q;
    uint32_t size = 0, target = 0;
    {
        std::lock_guard lock(g_mu);
        q.swap(g_take_off_queue);
        g_take_off_pending.store(false, std::memory_order_release);
        size = g_take_off_size, target = g_take_off_target;
    }
    for (const KilnEntity creature : q) {
        uint8_t* e = nullptr;
        if (!emit_slot(ctx, iter, g_take_off_slot, ecs_hash(kTakeOffEventName), size, &e)) return;  // asked again later
        std::memset(e + 8, 0, size - 8);
        std::memcpy(e + target, &creature, 4);
        g_sent.fetch_add(1, std::memory_order_relaxed);
    }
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
    g_noise_queue.clear();
    g_noise_pending.store(false, std::memory_order_release);
    g_take_off_queue.clear();
    g_take_off_pending.store(false, std::memory_order_release);
    g_queue_warned = false;
    g_npc_queue_warned = false;
    g_noise_queue_warned = false;
    g_noise_range_warned = false;
    g_noise_awareness_warned = false;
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

// NoiseEvent layout by the running game's reflection (tick thread only; cached under g_mu once resolved).
bool resolve_noise_layout(NoiseLayout* out) {
    {
        std::lock_guard lock(g_mu);
        if (g_noise_layout.ok) {
            *out = g_noise_layout;
            return true;
        }
    }
    TypeInfo ti;
    std::string err;
    NoiseLayout nl;
    uint32_t s_sz = 0, p_sz = 0, r_sz = 0, a_sz = 0, f_sz = 0;
    FieldRef flags_ref;
    int64_t sneak_bit = -1;
    const bool core = type_info("keen::ecs::NoiseEvent", &ti, &err) && ti.size >= 32 && ti.size <= 1024 &&
                      field_layout(ti, "senderId", &nl.off_sender, &s_sz) && s_sz == 4 &&
                      field_layout(ti, "senderEntityTags", &nl.off_tags, &nl.tags_bytes) &&
                      (nl.tags_bytes % 16) == 0 && nl.tags_bytes <= sizeof(NoiseCmd::tags) &&
                      field_layout(ti, "position", &nl.off_pos, &p_sz) && p_sz == 12 &&
                      field_layout(ti, "range", &nl.off_range, &r_sz) && r_sz == 4 &&
                      field_layout(ti, "awareness", &nl.off_awareness, &a_sz) && a_sz == 4 &&
                      field_layout(ti, "flags", &nl.off_flags, &f_sz) && f_sz == 1 &&
                      resolve_path(ti, "flags", &flags_ref, &err) && flags_ref.enum_type != 0 &&
                      enum_value(flags_ref.enum_type, "IsSneaking", &sneak_bit) && sneak_bit >= 0 && sneak_bit < 8 &&
                      nl.off_sender + 4 <= ti.size && nl.off_tags + nl.tags_bytes <= ti.size &&
                      nl.off_pos + 12 <= ti.size && nl.off_range + 4 <= ti.size &&
                      nl.off_awareness + 4 <= ti.size && nl.off_flags + 1 <= ti.size;
    if (!core) {
        if (!g_noise_logged) {
            g_noise_logged = true;
            KC_W("make_noise: this build's reflection has no usable keen::ecs::NoiseEvent layout (%s): Creatures.MakeNoise is unavailable",
                 err.empty() ? "field or size mismatch" : err.c_str());
        }
        return false;
    }
    nl.event_size = ti.size;
    nl.sneaking_mask = static_cast<uint8_t>(1u << sneak_bit);
    TypeInfo etc;
    std::string etc_err;
    uint32_t etc_sz = 0;
    if (type_info("keen::ecs::EntityTagContainer", &etc, &etc_err) &&
        field_layout(etc, "tags", &nl.etc_tags_off, &etc_sz) && etc_sz == 8 && nl.etc_tags_off + 8 <= etc.size) {
        nl.has_etc = true;
    }
    nl.ok = true;
    {
        std::lock_guard lock(g_mu);
        g_noise_layout = nl;
    }
    *out = nl;
    return true;
}

// DynamicEnemy01BehaviorState noise-readback layout by reflection (tick thread only).
bool resolve_last_noise_layout(LastNoiseLayout* out) {
    if (g_last_noise_layout.ok) {
        *out = g_last_noise_layout;
        return true;
    }
    TypeInfo ti;
    std::string err;
    LastNoiseLayout ll;
    uint32_t lp_sz = 0, rp_sz = 0, ne_sz = 0;
    FieldRef type_ref, time_ref;
    int64_t noise_val = -1;
    const bool ok = type_info("keen::ecs::DynamicEnemy01BehaviorState", &ti, &err) &&
                    field_layout(ti, "lastNoisePosition", &ll.off_last_pos, &lp_sz) && lp_sz == 12 &&
                    field_layout(ti, "reactToNoisePosition", &ll.off_react_pos, &rp_sz) && rp_sz == 12 &&
                    field_layout(ti, "noiseEntityId", &ll.off_noise_entity, &ne_sz) && ne_sz == 4 &&
                    resolve_path(ti, "awarenessData.lastSuspiciousEventType", &type_ref, &err) && type_ref.bytes == 1 &&
                    type_ref.enum_type != 0 && enum_value(type_ref.enum_type, "Noise", &noise_val) &&
                    noise_val >= 0 && noise_val <= 255 &&
                    resolve_path(ti, "awarenessData.lastSuspiciousPositionUpdate", &time_ref, &err) && time_ref.bytes == 8 &&
                    ll.off_last_pos + 12 <= ti.size && ll.off_react_pos + 12 <= ti.size &&
                    ll.off_noise_entity + 4 <= ti.size && type_ref.offset + 1 <= ti.size && time_ref.offset + 8 <= ti.size;
    if (!ok) {
        if (!g_last_noise_logged) {
            g_last_noise_logged = true;
            KC_W("last_noise: this build's reflection has no usable DynamicEnemy01BehaviorState noise fields (%s): CreatureRef.LastNoise is unavailable",
                 err.empty() ? "field or size mismatch" : err.c_str());
        }
        return false;
    }
    ll.off_susp_type = type_ref.offset;
    ll.off_susp_time = time_ref.offset;
    ll.noise_event_type = static_cast<uint8_t>(noise_val);
    ll.ok = true;
    g_last_noise_layout = ll;
    *out = ll;
    return true;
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

        // Dedicated NoiseEvent emitter (since 1.0, kiln#425) so an absent or renamed NoiseEvent on a future game build
        // disables only Creatures.MakeNoise without taking down kiln_creatures' other commands.
        const KilnStr noise_ev = kstr(kNoiseEventName);
        g_noise_hash = ecs_hash(kNoiseEventName);
        KilnProgramDesc nd{};
        nd.size = sizeof nd;
        nd.flags = KILN_PROGRAM_SYSTEM | KILN_PROGRAM_HOST_ONLY;
        nd.name = kstr("kiln_creatures_noise");
        nd.each = &noise_each;
        nd.events_out = KilnNames{&noise_ev, 1, 0};
        if (W->register_program(g_owner, &nd, &g_noise_prog) == KILN_OK) {
            g_noise_slot = W->program_slot(g_noise_prog, KILN_SLOT_EVENT_OUT, noise_ev);
            g_noise_ok = g_noise_slot >= 0;
            KC_I("program kiln_creatures_noise accepted (event-out slot %d)", g_noise_slot);
        } else {
            KC_W("program kiln_creatures_noise was refused by kiln.world: Creatures.MakeNoise is off");
        }
        // The take-off of circle orders (since 1.0), a program of its own for the same reason
        const KilnStr fly_ev = kstr(kTakeOffEventName);
        KilnProgramDesc fd{};
        fd.size = sizeof fd;
        fd.flags = KILN_PROGRAM_SYSTEM | KILN_PROGRAM_HOST_ONLY;
        fd.name = kstr("kiln_creatures_take_off");
        fd.each = &take_off_each;
        fd.events_out = KilnNames{&fly_ev, 1, 0};
        if (W->register_program(g_owner, &fd, &g_take_off_prog) == KILN_OK) {
            g_take_off_slot = W->program_slot(g_take_off_prog, KILN_SLOT_EVENT_OUT, fly_ev);
            KC_I("program kiln_creatures_take_off accepted (event-out slot %d)", g_take_off_slot);
        } else {
            KC_W("program kiln_creatures_take_off was refused by kiln.world: a circle order waits until a flyer takes off by itself");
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
bool program_noise_active() { return active(g_noise_prog, g_noise_ok) && g_noise_slot >= 0; }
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

KilnResult KILN_CALL program_make_noise(const KilnCreatureNoiseRequest* req) {
    if (!req || req->size < sizeof(KilnCreatureNoiseRequest) || req->reserved != 0 || (req->flags & ~KILN_NOISE_SNEAKING) != 0)
        return KILN_ERR_INVALID_ARGUMENT;
    auto valid_coord = [](double v) {
        return std::isfinite(v) && std::isfinite(static_cast<float>(v)) && std::abs(v) <= kMaxNoiseCoord;
    };
    if (!valid_coord(req->position.x) || !valid_coord(req->position.y) || !valid_coord(req->position.z) ||
        !std::isfinite(req->range) || req->range <= 0.0f || !std::isfinite(req->awareness) || req->awareness < 0.0f)
        return KILN_ERR_INVALID_ARGUMENT;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!world() || !program_noise_active()) return KILN_ERR_UNAVAILABLE;
    NoiseLayout nl;
    if (!resolve_noise_layout(&nl)) return KILN_ERR_UNAVAILABLE;

    NoiseCmd cmd{};
    cmd.source = req->source;
    cmd.pos[0] = static_cast<float>(req->position.x);
    cmd.pos[1] = static_cast<float>(req->position.y);
    cmd.pos[2] = static_cast<float>(req->position.z);
    cmd.range = req->range;
    cmd.awareness = req->awareness;
    cmd.flags = (req->flags & KILN_NOISE_SNEAKING) ? nl.sneaking_mask : 0;

    // Copy sender's EntityTagContainer tags on the tick thread while the entity is live.
    if (req->source != 0 && nl.has_etc && nl.tags_bytes >= 16) {
        uint32_t tpl_size = 0;
        if (const void* tpl = W && W->template_component ? W->template_component(req->source, H::EntityTagContainer, &tpl_size) : nullptr) {
            struct BlobArrayHead { int32_t rel; uint32_t count; } head{};
            const auto* field = static_cast<const uint8_t*>(tpl) + nl.etc_tags_off;
            if (seh_read(field, &head, sizeof head) && head.rel != 0 && head.count > 0) {
                const uint32_t max_entries = std::min(nl.tags_bytes, static_cast<uint32_t>(sizeof cmd.tags)) / 16u;
                const uint32_t n = std::min(head.count, max_entries);
                const uint8_t* data = field + head.rel;
                if (n > 0 && seh_read(data, cmd.tags, n * 16u)) cmd.tags_len = n * 16u;
            }
        }
    }

    std::lock_guard lock(g_mu);
    if (req->range > kTestedNoiseRange && !g_noise_range_warned) {
        g_noise_range_warned = true;
        KC_W("Creatures.MakeNoise: range %.1f m exceeds the game's tested 50 m noise range; emitting anyway", req->range);
    }
    if (req->awareness > kTestedNoiseAwareness && !g_noise_awareness_warned) {
        g_noise_awareness_warned = true;
        KC_W("Creatures.MakeNoise: awareness %.2f exceeds the tested 1.0 awareness range (game default 0.1); emitting anyway",
             req->awareness);
    }
    g_noise_queue.push_back(cmd);
    g_noise_pending.store(true, std::memory_order_release);
    if (g_noise_queue.size() > kTestedQueue && !g_noise_queue_warned) {
        g_noise_queue_warned = true;
        KC_W("noise queue exceeded the tested %zu noises in one step (%zu queued); the game's own event buffer may drop excess noises",
             kTestedQueue, g_noise_queue.size());
    }
    return KILN_OK;
}

bool program_take_off_active() {
    if (!g_take_off_tried) {
        g_take_off_tried = true;
        TypeInfo ti;
        std::string err;
        uint32_t off = 0, size = 0;
        if (type_info("keen::ecs::StartFlyingEvent", &ti, &err) && field_layout(ti, "targetId", &off, &size) &&
            size == sizeof(KilnEntity) && off >= sizeof(int64_t) && off + size <= ti.size && ti.size <= 256) {
            std::lock_guard lock(g_mu);
            g_take_off_size = ti.size;
            g_take_off_target = off;
        } else {
            KC_W("circle: this build has no StartFlyingEvent as expected: an order waits until a flyer takes off by itself");
        }
    }
    return g_take_off_size != 0 && active(g_take_off_prog, g_take_off_slot >= 0);
}

void program_take_off(KilnEntity e) {
    std::lock_guard lock(g_mu);
    if (std::find(g_take_off_queue.begin(), g_take_off_queue.end(), e) == g_take_off_queue.end()) g_take_off_queue.push_back(e);
    g_take_off_pending.store(true, std::memory_order_release);
}

KilnResult KILN_CALL program_last_noise(KilnEntity e, KilnCreatureLastNoise* out) {
    if (!out || out->size < sizeof(KilnCreatureLastNoise)) return KILN_ERR_INVALID_ARGUMENT;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!world() || !entity_exists(e)) return KILN_ERR_NOT_FOUND;
    LastNoiseLayout ll;
    if (!resolve_last_noise_layout(&ll)) return KILN_ERR_UNAVAILABLE;

    KilnCreatureLastNoise r{};
    r.size = sizeof r;
    uint32_t n = 0;
    auto* c = static_cast<const uint8_t*>(component(e, H::Dyn, &n));
    if (c) {
        if (ll.off_last_pos + 12 > n || ll.off_react_pos + 12 > n || ll.off_noise_entity + 4 > n ||
            ll.off_susp_type + 1 > n || ll.off_susp_time + 8 > n)
            return KILN_ERR_UNAVAILABLE;
        float lp[3] = {}, rp[3] = {};
        uint32_t src = 0;
        uint8_t susp_type = 0;
        int64_t susp_time = 0;
        if (!seh_read(c + ll.off_last_pos, lp, 12) || !seh_read(c + ll.off_react_pos, rp, 12) ||
            !seh_read(c + ll.off_noise_entity, &src, 4) || !seh_read(c + ll.off_susp_type, &susp_type, 1) ||
            !seh_read(c + ll.off_susp_time, &susp_time, 8))
            return KILN_ERR_UNAVAILABLE;
        const bool last_was_noise = (susp_time != 0 && susp_type == ll.noise_event_type);
        const bool has_last_pos = (lp[0] != 0.0f || lp[1] != 0.0f || lp[2] != 0.0f);
        const bool has_react_pos = (rp[0] != 0.0f || rp[1] != 0.0f || rp[2] != 0.0f);
        const bool heard = has_last_pos || has_react_pos || src != 0 || last_was_noise;
        if (heard) {
            r.flags |= KILN_CREATURE_NOISE_HEARD;
            if (last_was_noise) r.flags |= KILN_CREATURE_NOISE_LATEST_SUSPICION;
            if (has_react_pos) r.flags |= KILN_CREATURE_NOISE_HAS_REACT_POS;
            r.position = {lp[0], lp[1], lp[2]};
            r.react_position = {rp[0], rp[1], rp[2]};
            r.last_suspicious_time = susp_time;
            if (src != 0) {
                if (entity_exists(src)) r.source = src;
                else r.flags |= KILN_CREATURE_NOISE_SOURCE_GONE;
            }
        }
    }
    const uint32_t keep = out->size;
    std::memcpy(out, &r, std::min<size_t>(keep, sizeof r));
    out->size = keep;
    return KILN_OK;
}

bool program_take_off_active() {
    if (!g_take_off_tried) {
        g_take_off_tried = true;
        TypeInfo ti;
        std::string err;
        uint32_t off = 0, size = 0;
        if (type_info("keen::ecs::StartFlyingEvent", &ti, &err) && field_layout(ti, "targetId", &off, &size) &&
            size == sizeof(KilnEntity) && off >= sizeof(int64_t) && off + size <= ti.size && ti.size <= 256) {
            std::lock_guard lock(g_mu);
            g_take_off_size = ti.size;
            g_take_off_target = off;
        } else {
            KC_W("circle: this build has no StartFlyingEvent as expected: an order waits until a flyer takes off by itself");
        }
    }
    return g_take_off_size != 0 && active(g_take_off_prog, g_take_off_slot >= 0);
}

void program_take_off(KilnEntity e) {
    std::lock_guard lock(g_mu);
    if (std::find(g_take_off_queue.begin(), g_take_off_queue.end(), e) == g_take_off_queue.end()) g_take_off_queue.push_back(e);
    g_take_off_pending.store(true, std::memory_order_release);
}

}  // namespace kcr
