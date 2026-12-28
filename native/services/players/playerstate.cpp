// SPDX-License-Identifier: MIT
// gate: binder playerState (what a player is doing, read from the game's components)
// kiln.playerstate inside kiln-players.dll (kiln_playerstate.h): what a player is doing, read from the game's components.
//
//  - A "source" is one field of a component plus the game enum that names its bits or values. Both come from the game's
//    reflection (TypeByHash) on the running build: nothing here depends on an offset compiled into Kiln, and a state
//    the game adds shows up with its own name. A source that does not resolve reads as unknown.
//  - Reads run on the world's own thread with no sim step running (the managed pump calls them in Pre): every field
//    read is guarded, a fault makes that entity read as unknown, the server runs on.
//  - Stopping an action calls the game's own reset (0x34040 on server 26430253), what actor_simulation_start does to a
//    sequence whose keep-alive failed. Evidence: docs/re/player-state.md.
//  - A client action can only be refused before the game's program runs it, and the game copies a client's input in
//    inside the sim step, after Pre: so while a listener asks for it, new versions are held for one step at the start
//    of DeliverEvents, the last call before the programs ("holding client actions" below).
#include <windows.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <cctype>
#include <cstdarg>
#include <cstddef>
#include <cstdio>
#include <cmath>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <string>
#include <string_view>
#include <vector>

#include "kiln_api.h"
#include "buff_merge.h"
#include "client_leases.h"
#include "../rules/updraft_math.h"
#include "game_functions/abilities.g.h"
#include "game_functions/content.g.h"
#include "game_functions/gamedata.g.h"
#include "game_functions/gameplay.g.h"
#include "game_functions/npcai.g.h"
#include "game_functions/players.g.h"
#include "game_functions/world.g.h"
#include "gear_visibility.h"
#include "held_inputs.h"
#include "kiln_playerstate.h"
#include "near_enemies.h"
#include "player_input.h"
#include "playerstate.h"
#include "services/kiln_build.h"
#include "services/kiln_client.h"
#include "services/kiln_players.h"
#include "services/kiln_world.h"

namespace kiln::playerstate {
namespace {
namespace gf = kiln::gate::functions;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnBuildApi* g_build = nullptr;
const KilnClientApi* g_client = nullptr;
const KilnBuffRoomV1* g_buff_room = nullptr;

void logf(int level, const char* fmt, ...) {
    if (!g_api) return;
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (n < 0) return;
    if (n > static_cast<int>(sizeof buf) - 1) n = sizeof buf - 1;
    g_api->log(g_owner, level, KilnStr{buf, static_cast<size_t>(n)});
}
#define PSI(...) logf(KILN_LOG_INFO, "playerstate: " __VA_ARGS__)
#define PSW(...) logf(KILN_LOG_WARN, "playerstate: " __VA_ARGS__)

KilnStr kstr(const char* s) { return KilnStr{s, std::strlen(s)}; }

const KilnBuffRoomV1* buff_room() {
    if (g_buff_room || !g_api || !g_api->service) return g_buff_room;
    g_buff_room = valid_buff_room(g_api->service(kstr(KILN_BUFF_ROOM_SERVICE), KILN_BUFF_ROOM_VERSION));
    return g_buff_room;
}

constexpr uint32_t fnv1a(std::string_view s, uint32_t h = 0x811c9dc5u) {
    for (unsigned char c : s) h = (h ^ c) * 0x1000193u;
    return h;
}

bool seh_copy(const void* from, void* to, size_t n) {
    __try {
        std::memcpy(to, from, n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
template <class T>
bool rd(uintptr_t a, T& v) {
    return a && seh_copy(reinterpret_cast<const void*>(a), &v, sizeof v);
}

// ------------------------------------------------------------------------------------------- the game's functions ----
struct EntityTime {
    uint32_t entity, pad;
    int64_t time;
};

struct ResolvedFns {
    bool type_by_hash = false;
    bool get_component = false;
    bool get_transform = false;
    bool item_find = false;
    bool buff_find = false;
    bool sub_sequence = false;
    bool action_reset = false;
    bool trigger = false;
} F;

struct TypeLayout {
    int64_t qname = 32, inner = 56, size = 64, count = 72, kind = 76, fields = 88, enums = 96;
    int64_t field_stride = 48, field_type = 16, field_offset = 24, enum_stride = 40, enum_value = 16;
} T;
int64_t g_clock = -1, g_period = -1, g_storage = -1;

enum : uint32_t { K_ENUM = 0x0C, K_TYPEDEF = 0x11, K_STRUCT = 0x12 };

// ----------------------------------------------------------------------------------------------- reflection ----
struct Rec {
    uintptr_t p = 0;
    uint32_t size = 0, count = 0, kind = 0;
    uintptr_t inner = 0, fields = 0, enums = 0;
};

bool load(uintptr_t p, Rec* r) {
    uint32_t kind = 0;
    if (!p || !rd(p + T.size, r->size) || !rd(p + T.count, r->count) || !rd(p + T.kind, kind) ||
        !rd(p + T.inner, r->inner) || !rd(p + T.fields, r->fields) || !rd(p + T.enums, r->enums))
        return false;
    r->p = p;
    r->kind = kind & 0xFF;
    return r->size < (1u << 24) && r->count < 4096;
}

bool resolve(uintptr_t p, Rec* r) {
    for (int i = 0; i < 8; ++i) {
        if (!load(p, r)) return false;
        if (r->kind != K_TYPEDEF) return true;
        p = r->inner;
    }
    return false;
}

std::string text(uintptr_t p, uint64_t n) {
    if (!p || n == 0 || n > 256) return {};
    std::string s(static_cast<size_t>(n), '\0');
    return seh_copy(reinterpret_cast<const void*>(p), s.data(), s.size()) ? s : std::string{};
}

uintptr_t guarded_type(uint32_t hash) {
    if (!F.type_by_hash) return 0;
    const auto res = gf::content::typeByHash::call(g_owner, hash);
    return res.ok() ? reinterpret_cast<uintptr_t>(res.value) : 0;
}
uintptr_t type_named(std::string_view name) { return guarded_type(fnv1a(name)); }

// One field of a struct, base classes included (a struct's inner record is its base).
bool find_field(uintptr_t type, std::string_view name, int64_t* off, uintptr_t* ftype) {
    for (int depth = 0; depth < 6 && type; ++depth) {
        Rec r;
        if (!resolve(type, &r) || r.kind != K_STRUCT) return false;
        for (uint32_t i = 0; i < r.count; ++i) {
            const uintptr_t f = r.fields + static_cast<uintptr_t>(i) * static_cast<uintptr_t>(T.field_stride);
            uintptr_t np = 0, tp = 0;
            uint64_t nl = 0, o = 0;
            if (!rd(f, np) || !rd(f + 8, nl) || !rd(f + T.field_type, tp) || !rd(f + T.field_offset, o)) return false;
            if (text(np, nl) == name) {
                *off = static_cast<int64_t>(o);
                *ftype = tp;
                return true;
            }
        }
        type = r.inner;
    }
    return false;
}

struct Field {
    int64_t off = -1;
    uint32_t width = 0;
    uintptr_t type = 0;
    explicit operator bool() const { return off >= 0; }
};

// "currentAction.triggerContext.usedItem.itemId" inside a type.
Field path_in(uintptr_t type, std::string_view path) {
    Field out;
    int64_t base = 0;
    while (type) {
        const size_t dot = path.find('.');
        const std::string_view head = path.substr(0, dot);
        int64_t off = 0;
        uintptr_t ft = 0;
        if (!find_field(type, head, &off, &ft)) return Field{};
        base += off;
        if (dot == std::string_view::npos) {
            Rec r;
            if (!resolve(ft, &r)) return Field{};
            out.off = base;
            out.width = r.size;
            out.type = ft;
            return out;
        }
        type = ft;
        path = path.substr(dot + 1);
    }
    return Field{};
}

Field field_of(std::string_view type, std::string_view path) { return path_in(type_named(type), path); }

// ----------------------------------------------------------------------------------------------- components ----
enum Comp : uint32_t {
    C_ACTOR, C_LOCO, C_PSTATE, C_PINPUT, C_AINPUT, C_CLIMB, C_HOOK, C_RANGED, C_FISH, C_COOK, C_ENV, C_ATTR, C_NETACTOR,
    C_SLOTS, C_BUFFS, C_INV, C_BUFFNET, C_CONSUMED, C_COLLIDER, C_NPC, C_NPC_DIALOG, C_IMPULSE, C_COUNT,
};
constexpr std::array<const char*, C_COUNT> kCompNames = {
    "keen::ecs::Actor", "keen::ecs::DynamicLocomotion", "keen::ecs::PlayerState", "keen::ecs::PlayerInput",
    "keen::ecs::ActorInput", "keen::ecs::Climb", "keen::ecs::HookShot", "keen::ecs::NetworkRangedWeapon",
    "keen::ecs::NetworkFishing", "keen::ecs::NetworkCookingData", "keen::ecs::EnvironmentSensor",
    "keen::ecs::NetworkPlayerAttributes", "keen::ecs::NetworkActor", "keen::ecs::SlotSelection",
    "keen::ecs::BuffContainer", "keen::ecs::Inventory", "keen::ecs::BuffNetworkData", "keen::ecs::ServerConsumedPlayerInput",
    "keen::ecs::MovementCollider", "keen::ecs::DynamicNpcState", "keen::ecs::DynamicNpcDialog", "keen::ecs::Impulse",
};
std::array<uint32_t, C_COUNT> g_comp_hash{};

struct Source {
    uint32_t id;
    Comp comp;
    const char* path;
    const char* enum_type;
    uint32_t kind;  // 0 enum, 1 mask
    uint32_t tier;
    Field field{};
    bool resolved = false;
    struct Entry {
        uint64_t value;
        std::string name;
    };
    std::vector<Entry> entries{};
};

constexpr uint32_t kActor = KILN_PLAYERSTATE_WANT_ACTOR, kMotion = KILN_PLAYERSTATE_WANT_MOTION, kInput = KILN_PLAYERSTATE_WANT_INPUT,
                   kExtra = KILN_PLAYERSTATE_WANT_EXTRA;
Source g_sources[] = {
    {1, C_ACTOR, "currentState", "keen::actor::StateFlag", 1, kActor},
    {2, C_LOCO, "state", "keen::ecs::LocomotionState", 0, kMotion},
    {3, C_PSTATE, "playerStateMask", "keen::ecs::PlayerFlags", 1, kMotion},
    {4, C_LOCO, "flags", "keen::ecs::LocomotionFlags", 1, kMotion},
    {5, C_PINPUT, "fromClient.mask", "keen::ecs::ClientPlayerFlags", 1, kInput},
    {6, C_ACTOR, "currentAbilityMask", "keen::actor::AbilityFlag", 1, kActor},
    {7, C_PINPUT, "fromClient.digitalInput", "keen::ecs::PlayerInputType", 1, kInput},
    {8, C_ACTOR, "currentAction.triggerContext.triggerType", "keen::actor::ActionSequenceTrigger", 0, kActor},
    {9, C_LOCO, "jumpType", "keen::actor::JumpType", 0, kMotion},
    {10, C_AINPUT, "lastLocomotionSpeed", "keen::ecs::LocomotionSpeedSelector", 0, kInput},
    {11, C_ACTOR, "currentColliderMode", "keen::ecs::ColliderMode", 0, kActor},
    {12, C_CLIMB, "climbState", "keen::ecs::ClimbState", 0, kExtra},
    {13, C_CLIMB, "climbType", "keen::ecs::ClimbType", 0, kExtra},
    {14, C_HOOK, "hookShotState", "keen::ecs::HookShotState", 0, kExtra},
    {15, C_HOOK, "hookShotType", "keen::ecs::HookShotType", 0, kExtra},
    {16, C_RANGED, "currentState", "keen::ranged_weapon::State", 0, kExtra},
    {17, C_FISH, "state", "keen::fishing::State", 0, kExtra},
    {18, C_COOK, "mask", "keen::ecs::CookingFlags", 1, kExtra},
    {19, C_ATTR, "revivieData.state", "keen::ecs::ReviveState", 0, kExtra},
    {20, C_ENV, "fogType", "keen::FogType", 0, kExtra},
    {21, C_ENV, "temperature", "keen::TemperatureVoxelType", 0, kExtra},
};
constexpr uint32_t kSourceCount = sizeof(g_sources) / sizeof(g_sources[0]);

struct Fields {
    // Actor
    Field pb_state, pb_set, pb_unset, pb_played, pb_length, pb_sub;
    Field seq_id, seq_time, seq_call;
    Field input, used_slot, used_item, used_pide, ammo_item, cost_item, host;
    // DynamicLocomotion, PlayerState, PlayerInput
    Field jump_count, last_jump, water, can_swim, can_dive, glider_time;
    // NetworkActor
    Field na_state, na_set, na_unset, na_seq, na_seq_time, na_seq_call, na_item, na_trigger;
    // NetworkPlayerAttributes
    Field v_health, v_health_max, v_stamina, v_stamina_max, v_mana, v_mana_max, v_heat, v_heat_max, v_special, v_special_max,
        v_fog, v_fog_max, v_oxygen, v_oxygen_max, v_level, v_comfort;
    // SlotSelection
    Field slot_equipment, slot_held_slot, slot_held_item, slot_hotbar, slot_bars;
    // BuffContainer, BuffNetworkData
    Field b_food, b_buff, b_debuff, b_rested, b_terrain, bn_life, bn_end, bn_level;
    // ActorInput
    Field ctx_used_slot, ctx_used_item;
    // PlayerInput.fromClient.camera (keen::ecs::ClientCamera)
    Field cam_pos, cam_rot, cam_dist, cam_fov;
    // PlayerInput.fromClientIsReadyForGameplay (kiln.players' gameplay flag, since 0.2.0-dev.32.17)
    Field gameplay;
    // game data
    Field item_category, item_ammo, item_slot, item_buff, item_name, buff_slot, sub_name;
};
Fields L;
std::vector<std::string> g_equip_names;

// keen::ecs::NetworkPlayerAttributes' leaf fields (attributes_field, since 0.2.0-dev.32.37), read once in resolve_all.
struct AttrField {
    std::string name;
    uint32_t offset = 0, width = 0, kind = 0;
};
std::vector<AttrField> g_attr_fields;

struct ClientAction {
    std::string name;
    int64_t offset = -1, version = -1, consumed = -1;  // in PlayerInput, PlayerInput, ServerConsumedPlayerInput
    uint32_t bytes = 0;
};
std::vector<ClientAction> g_client_actions;
std::array<int32_t, KILN_PLAYERSTATE_CLIENT_ACTIONS> g_client_action_versions{};  // the version offsets, for the guarded loop

std::once_flag g_once;
std::atomic<bool> g_ready{false};
bool g_reflection = false, g_cancel = false, g_names = false, g_items = false, g_lab = false;
// The glider's updraft (1.0, updraft()): where the pushes waiting on a character are, and the state bit that keeps them
kiln_updraft::Lifts g_lifts;
uint64_t g_hanging = 0;
uint64_t g_enemy_flags = 0;  // HasAggro and InCombat: read_enemy_flags
bool g_hold_ok = false;  // the hold point is hooked: client actions can be held and canceled
uint32_t g_resolved = 0;
std::string g_detail;
std::atomic<uint64_t> g_scans{0}, g_entities{0};

void add_detail(const std::string& s) {
    if (g_detail.size() < 150) g_detail += (g_detail.empty() ? "" : "; ") + s;
}

template <class T>
T rd_field(const uint8_t* p, const Field& f, T fallback = T{}) {
    if (!p || f.off < 0) return fallback;
    T v = fallback;
    std::memcpy(&v, p + f.off, sizeof v < f.width ? sizeof v : f.width);
    return v;
}

// Enum entries by the type's own table. A bitmask's enum holds bit numbers.
void load_enum(Source& s) {
    const uintptr_t t = type_named(s.enum_type);
    Rec r;
    if (!t || !resolve(t, &r) || r.kind != K_ENUM || !r.enums) {
        PSW("source %u: enum %s is not in the game's reflection on this build: its states read unknown", s.id, s.enum_type);
        add_detail(std::string("no enum ") + s.enum_type);
        return;
    }
    s.entries.reserve(r.count);
    for (uint32_t i = 0; i < r.count; ++i) {
        const uintptr_t e = r.enums + static_cast<uintptr_t>(i) * static_cast<uintptr_t>(T.enum_stride);
        uintptr_t np = 0;
        uint64_t nl = 0, value = 0;
        if (!rd(e, np) || !rd(e + 8, nl) || !rd(e + T.enum_value, value)) continue;
        std::string name = text(np, nl);
        if (name.empty()) continue;
        s.entries.push_back({value, std::move(name)});
    }
    s.resolved = s.field && !s.entries.empty();
    if (!s.field) {
        PSW("source %u: %s.%s is not in the game's reflection on this build: its states read unknown", s.id, kCompNames[s.comp], s.path);
        add_detail(std::string("no field ") + s.path);
    }
}

// The actions a client sends: every field of the two input structs with a versionData field. Their consumed version in
// ServerConsumedPlayerInput is named after them, except for three admin ones.
void collect_client_actions(const char* group) {
    const uintptr_t pi = type_named("keen::ecs::PlayerInput");
    const uintptr_t scpi = type_named("keen::ecs::ServerConsumedPlayerInput");
    int64_t group_off = 0;
    uintptr_t group_type = 0;
    if (!find_field(pi, group, &group_off, &group_type)) return;
    Rec r;
    if (!resolve(group_type, &r) || r.kind != K_STRUCT) return;
    for (uint32_t i = 0; i < r.count && g_client_actions.size() < KILN_PLAYERSTATE_CLIENT_ACTIONS; ++i) {
        const uintptr_t f = r.fields + static_cast<uintptr_t>(i) * static_cast<uintptr_t>(T.field_stride);
        uintptr_t np = 0, tp = 0;
        uint64_t nl = 0, off = 0;
        if (!rd(f, np) || !rd(f + 8, nl) || !rd(f + T.field_type, tp) || !rd(f + T.field_offset, off)) continue;
        const std::string name = text(np, nl);
        int64_t ver = 0;
        uintptr_t vt = 0;
        Rec fr;
        if (name.empty() || !resolve(tp, &fr) || fr.kind != K_STRUCT || !find_field(tp, "versionData", &ver, &vt)) continue;
        ClientAction a;
        a.name = name;
        a.offset = group_off + static_cast<int64_t>(off);
        a.version = a.offset + ver;
        a.bytes = fr.size;
        std::string consumed = "consumed" + name;
        consumed[8] = static_cast<char>(std::toupper(static_cast<unsigned char>(consumed[8])));
        if (name == "adminSpawnCommand") consumed = "consumedAdminSpawnAction";
        else if (name == "adminKillFaction") consumed = "consumedAdminKillFactionAction";
        else if (name == "adminDebugEnemyAction") consumed = "consumedDebugEnemyAction";
        int64_t c = 0;
        uintptr_t ct = 0;
        if (scpi && find_field(scpi, consumed, &c, &ct)) a.consumed = c;
        g_client_actions.push_back(std::move(a));
    }
}

// The leaf fields of a struct, nested structs walked with dotted names (bounded: reflection is data).
void collect_attr_fields(uintptr_t type, int64_t base, const std::string& prefix, int depth) {
    Rec r;
    if (depth > 4 || !resolve(type, &r) || r.kind != K_STRUCT || g_attr_fields.size() >= 512) return;
    if (r.inner && depth == 0) collect_attr_fields(r.inner, base, prefix, depth + 1);  // a base class's fields first
    for (uint32_t i = 0; i < r.count; ++i) {
        const uintptr_t f = r.fields + static_cast<uintptr_t>(i) * static_cast<uintptr_t>(T.field_stride);
        uintptr_t np = 0, tp = 0;
        uint64_t nl = 0, off = 0;
        if (!rd(f, np) || !rd(f + 8, nl) || !rd(f + T.field_type, tp) || !rd(f + T.field_offset, off)) continue;
        const std::string name = text(np, nl);
        Rec fr;
        if (name.empty() || !resolve(tp, &fr)) continue;
        if (fr.kind == K_STRUCT && fr.count > 0) {
            collect_attr_fields(tp, base + static_cast<int64_t>(off), prefix + name + ".", depth + 1);
            continue;
        }
        AttrField a;
        a.name = prefix + name;
        a.offset = static_cast<uint32_t>(base + static_cast<int64_t>(off));
        a.width = fr.size;
        a.kind = fr.kind;
        if (a.name.size() < 64) g_attr_fields.push_back(std::move(a));
    }
}

void resolve_all() {
    for (uint32_t i = 0; i < C_COUNT; ++i) g_comp_hash[i] = fnv1a(kCompNames[i]);
    if (!F.type_by_hash || !F.get_component) {
        add_detail(!F.type_by_hash ? "the game's TypeByHash did not resolve" : "GetComponent did not resolve");
        PSW("%s on this build: every player state reads unknown, no player state event fires", g_detail.c_str());
        return;
    }
    if (!type_named("keen::ecs::Actor")) {
        add_detail("keen::ecs::Actor is not in the game's reflection");
        PSW("%s: every player state reads unknown, no player state event fires", g_detail.c_str());
        return;
    }
    for (Source& s : g_sources) {
        s.field = field_of(kCompNames[s.comp], s.path);
        load_enum(s);
        if (s.resolved) ++g_resolved;
    }
    g_reflection = g_resolved > 0;

    const auto ac = [](const char* p) { return field_of("keen::ecs::Actor", p); };
    L.pb_state = ac("currentAction.playbackContext.state");
    L.pb_set = ac("currentAction.playbackContext.setStateMask");
    L.pb_unset = ac("currentAction.playbackContext.unsetStateMask");
    L.pb_played = ac("currentAction.playbackContext.playedTime");
    L.pb_length = ac("currentAction.playbackContext.sequenceLength");
    L.pb_sub = ac("currentAction.playbackContext.subSequenceId.index");
    L.seq_id = ac("sequenceRuntimeId.sequenceId");
    L.seq_time = ac("sequenceRuntimeId.triggerTime");
    L.seq_call = ac("sequenceRuntimeId.callIndex");
    L.input = ac("currentAction.triggerContext.inputType");
    L.used_slot = ac("currentAction.triggerContext.usedItem.slotId");
    L.used_item = ac("currentAction.triggerContext.usedItem.itemId");
    L.used_pide = ac("currentAction.triggerContext.usedItem.pide");
    L.ammo_item = ac("currentAction.triggerContext.usedAmmunition.itemId");
    L.cost_item = ac("currentAction.triggerContext.costItem.itemId");
    L.host = ac("currentAction.triggerContext.interactionHostId");
    const auto lo = [](const char* p) { return field_of("keen::ecs::DynamicLocomotion", p); };
    L.jump_count = lo("jumpCount");
    L.last_jump = lo("lastJumpTime");
    L.water = lo("currentWaterState.waterDepth");
    L.can_swim = lo("canSwim");
    L.can_dive = lo("canDive");
    L.glider_time = field_of("keen::ecs::PlayerState", "gliderActivationTime");
    const auto na = [](const char* p) { return field_of("keen::ecs::NetworkActor", p); };
    L.na_state = na("currentState");
    L.na_set = na("setStateMask");
    L.na_unset = na("unsetStateMask");
    L.na_seq = na("sequenceRuntimeId.sequenceId");
    L.na_seq_time = na("sequenceRuntimeId.triggerTime");
    L.na_seq_call = na("sequenceRuntimeId.callIndex");
    L.na_item = na("usedItemId");
    L.na_trigger = na("triggerType");
    const auto at = [](const char* p) { return field_of("keen::ecs::NetworkPlayerAttributes", p); };
    L.v_health = at("health");
    L.v_health_max = at("healthMax");
    L.v_stamina = at("stamina");
    L.v_stamina_max = at("staminaMax");
    L.v_mana = at("mana");
    L.v_mana_max = at("manaMax");
    L.v_heat = at("bodyHeat");
    L.v_heat_max = at("bodyHeatMax");
    L.v_special = at("specialAbility");
    L.v_special_max = at("specialAbilityMax");
    L.v_fog = at("fogResistance");
    L.v_fog_max = at("fogResistanceMax");
    L.v_oxygen = at("oxygen");
    L.v_oxygen_max = at("oxygenMax");
    L.v_level = at("level");
    L.v_comfort = at("comfortLevel");
    collect_attr_fields(type_named("keen::ecs::NetworkPlayerAttributes"), 0, "", 0);
    const auto sl = [](const char* p) { return field_of("keen::ecs::SlotSelection", p); };
    L.slot_equipment = sl("equipment");
    L.slot_held_slot = sl("actionItem.slotId");
    L.slot_held_item = sl("actionItem.itemId");
    L.slot_hotbar = sl("actionbarSlotSelection.index");
    L.slot_bars = sl("actionbarEntityIds");
    if (L.slot_equipment) {
        Rec r;
        if (resolve(L.slot_equipment.type, &r) && r.kind == K_STRUCT)
            for (uint32_t i = 0; i < r.count && i < KILN_PLAYERSTATE_SLOTS; ++i) {
                const uintptr_t f = r.fields + static_cast<uintptr_t>(i) * static_cast<uintptr_t>(T.field_stride);
                uintptr_t np = 0;
                uint64_t nl = 0;
                if (rd(f, np) && rd(f + 8, nl)) g_equip_names.push_back(text(np, nl));
            }
    }
    const auto bc = [](const char* p) { return field_of("keen::ecs::BuffContainer", p); };
    L.b_food = bc("foodBuffs");
    L.b_buff = bc("genericBuffs");
    L.b_debuff = bc("genericDebuffs");
    L.b_rested = bc("restedBuff");
    L.b_terrain = bc("terrainDebuff");
    L.bn_life = field_of("keen::ecs::BuffNetworkData", "lifeTime");
    L.bn_end = field_of("keen::ecs::BuffNetworkData", "endOfLife");
    L.bn_level = field_of("keen::ecs::BuffNetworkData", "level");
    collect_client_actions("fromClient");
    collect_client_actions("fromAdminClient");
    for (size_t i = 0; i < g_client_actions.size(); ++i) g_client_action_versions[i] = static_cast<int32_t>(g_client_actions[i].version);
    const auto cam = [](const char* p) { return field_of("keen::ecs::PlayerInput", p); };
    L.cam_pos = cam("fromClient.camera.position");
    L.cam_rot = cam("fromClient.camera.orientation");
    L.cam_dist = cam("fromClient.camera.distance");
    L.cam_fov = cam("fromClient.camera.fovY");
    if (L.cam_pos.width != 24 || L.cam_rot.width != 16) L.cam_pos = L.cam_rot = Field{};  // not the layout aim() reads
    // kiln.players' gameplay flag: the game's one-byte bool, by name (its offset moves between builds)
    L.gameplay = cam("fromClientIsReadyForGameplay");
    if (L.gameplay && L.gameplay.width != 1) {
        PSW("PlayerInput.fromClientIsReadyForGameplay is %u bytes on this build, not the game's bool: players.gameplay is off", L.gameplay.width);
        L.gameplay = Field{};
    }
    L.ctx_used_slot = field_of("keen::ecs::ActorInput", "triggerContext.usedItem.slotId");
    L.ctx_used_item = field_of("keen::ecs::ActorInput", "triggerContext.usedItem.itemId");
    L.item_category = field_of("keen::ItemInfo", "category");
    L.item_ammo = field_of("keen::ItemInfo", "ammunitionType");
    L.item_slot = field_of("keen::ItemInfo", "equipment.slot");
    L.item_buff = field_of("keen::ItemInfo", "equipment.appliedBuff");
    L.item_name = field_of("keen::ItemInfo", "debugName");
    L.buff_slot = field_of("keen::BuffType", "slot");
    L.sub_name = field_of("keen::actor::ActorSubSequenceResource", "name");

    g_cancel = F.action_reset && L.seq_id && L.seq_time;
    {
        const Field waiting = field_of("keen::ecs::Impulse", "impulses");
        const Field push = field_of("keen::ecs::ImpulseData", "impulse"), alive = field_of("keen::ecs::ImpulseData", "keepAliveMask");
        Rec one;
        const uintptr_t type = type_named("keen::ecs::ImpulseData");
        if (waiting && push && alive && type && resolve(type, &one))
            g_lifts = {static_cast<uint32_t>(waiting.off), one.size, static_cast<uint32_t>(push.off), static_cast<uint32_t>(alive.off)};
        for (const Source::Entry& state : g_sources[0].entries)  // keen::actor::StateFlag: bit numbers
            if (state.name == "HangGliding" && state.value < 64) g_hanging = 1ull << state.value;
        g_enemy_flags = 0;
        for (const Source::Entry& state : g_sources[0].entries)
            if ((state.name == "HasAggro" || state.name == "InCombat") && state.value < 64) g_enemy_flags |= 1ull << state.value;
    }
    g_names = F.sub_sequence && L.sub_name;
    g_items = F.item_find && L.item_name && L.item_category;
    if (!g_cancel) {
        add_detail("the game's action reset did not resolve");
        PSW("the game's action reset did not resolve on this build: player actions can be seen but not canceled");
    }
    if (!g_names) PSW("the game's sequence lookup did not resolve on this build: action names read empty");
    if (!g_items) PSW("item details did not resolve on this build: event items carry only their id");
    if (!g_hold_ok) PSW("the point before the game's programs did not resolve on this build: client actions can be seen but not canceled");
    PSI("%u of %u state sources from the game's reflection, %u client actions (%s), actions %s, sequence names %s, item details %s", g_resolved,
        kSourceCount, static_cast<unsigned>(g_client_actions.size()), g_hold_ok ? "cancelable" : "observe only", g_cancel ? "cancelable" : "observe only",
        g_names ? "yes" : "no", g_items ? "yes" : "no");
}

void ensure() {
    std::call_once(g_once, [] {
        resolve_all();
        g_ready.store(true);
    });
}

// ------------------------------------------------------------------------------------------------- worlds ----
struct Worlds {
    uintptr_t server = 0, prediction = 0, client = 0;
    KilnEntity local = 0;
    bool any() const { return server || client; }
};

KilnEntity client_player() {
    if (!g_client || g_client->header.size < offsetof(KilnClientApi, state) + sizeof(g_client->state) ||
        !g_client->state) return 0;
    KilnClientState s{};
    s.size = sizeof s;
    return g_client->state(&s) == KILN_OK ? s.local_player : 0;
}

// Which worlds this thread may read. The server world's thread reads only the server world, also on a host.
Worlds worlds_here() {
    Worlds w;
    if (g_api->on_world_thread(KILN_WORLD_SERVER)) {
        w.server = g_api->world(KILN_WORLD_SERVER);
        return w;
    }
    if (g_api->on_world_thread(KILN_WORLD_CLIENT)) {
        w.client = g_api->world(KILN_WORLD_CLIENT);
        w.prediction = g_api->world(KILN_WORLD_PREDICTION);
        w.local = client_player();
    }
    return w;
}

struct PtrSize {
    const uint8_t* p;
    uint64_t size;
};

const uint8_t* comp_of(uintptr_t world, Comp c, uint32_t entity, uint64_t* size = nullptr) {
    if (!F.get_component) return nullptr;
    alignas(16) uint8_t out[48] = {};
    if (!gf::world::getComponent::call(g_owner, out, reinterpret_cast<void*>(world), g_comp_hash[c], entity).ok())
        return nullptr;
    PtrSize ps;
    std::memcpy(&ps, out, sizeof ps);
    if (size) *size = ps.size;
    return ps.size ? ps.p : nullptr;
}

// Whether the game looks for ground under a body, so that a missing Grounded flag says that nothing carries it. Its program
// actor_grounded asks for a MovementCollider, and on a villager it raises no Grounded, also while he stands (a lab;
// docs/kiln/services/abilities.md): DynamicNpcState tells him on a server, DynamicNpcDialog on a joined client.
bool seeks_ground(const Worlds& w, KilnEntity e) {
    const uintptr_t world = w.server ? w.server : w.client;
    if (comp_of(world, C_NPC, e) || comp_of(world, C_NPC_DIALOG, e)) return false;
    return !w.server || comp_of(world, C_COLLIDER, e);
}

// The gameplay flag of one player entity in `world` (that world's thread, no sim step running): 1 ready, 0 not yet,
// -1 not read (no PlayerInput on the entity, a fault, or the field is not resolved on this build).
int gameplay_of(uintptr_t world, KilnEntity e) {
    if (!world || !e || !L.gameplay || !F.get_component) return -1;
    uint64_t size = 0;
    const uint8_t* p = comp_of(world, C_PINPUT, e, &size);
    if (!p || static_cast<uint64_t>(L.gameplay.off) + 1 > size) return -1;
    uint8_t v = 0;
    if (!seh_copy(p + L.gameplay.off, &v, 1)) return -1;
    return v ? 1 : 0;
}

int64_t ecs_now(uintptr_t world) {
    if (!world || g_storage < 0 || g_clock < 0 || g_period < 0) return 0;
    __try {
        const uintptr_t s = world + static_cast<uintptr_t>(g_storage);
        const int64_t period = *reinterpret_cast<const int64_t*>(s + g_period);
        const uint32_t tick = *reinterpret_cast<const uint32_t*>(s + g_clock);
        return period * static_cast<int64_t>(tick);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return 0;
    }
}

// ---- reading one player ----
// All game memory goes through one guard: a fault leaves known as it was, and the fields read so far stand.
void read_authoritative(uintptr_t world, KilnEntity e, uint32_t want, KilnPlayerSnapshot* s) {
    const uint8_t* parts[C_COUNT] = {};
    for (const Source& src : g_sources) {
        if (!src.resolved || !(src.tier & want) || parts[src.comp]) continue;
        parts[src.comp] = comp_of(world, src.comp, e);
    }
    __try {
        for (const Source& src : g_sources) {
            const uint8_t* p = parts[src.comp];
            if (!src.resolved || !p || !(src.tier & want)) continue;
            uint64_t v = rd_field<uint64_t>(p, src.field);
            if (src.id == 1 && (rd_field<uint8_t>(p, L.pb_state) & 1) != 0)  // the running sequence's own state bits
                v = (v | rd_field<uint64_t>(p, L.pb_set)) & ~rd_field<uint64_t>(p, L.pb_unset);
            s->values[src.id] = v;
            s->known |= 1u << src.id;
        }
        if (const uint8_t* a = parts[C_ACTOR]) {
            KilnPlayerAction& ac = s->action;
            ac.sequence = rd_field<uint32_t>(a, L.seq_id);
            ac.trigger_time = rd_field<int64_t>(a, L.seq_time);
            ac.call_index = rd_field<uint8_t>(a, L.seq_call);
            ac.trigger = static_cast<uint16_t>(s->values[8]);
            ac.input = rd_field<uint8_t>(a, L.input);
            ac.played_ns = rd_field<int64_t>(a, L.pb_played);
            ac.length_ns = rd_field<int64_t>(a, L.pb_length);
            ac.sub_index = rd_field<uint8_t>(a, L.pb_sub);
            ac.used_slot = rd_field<uint64_t>(a, L.used_slot);
            ac.used_item = rd_field<uint32_t>(a, L.used_item);
            ac.used_pide = rd_field<uint32_t>(a, L.used_pide);
            ac.ammo_item = rd_field<uint32_t>(a, L.ammo_item);
            ac.cost_item = rd_field<uint32_t>(a, L.cost_item);
            // GameObjectId {u64 value; u8 type}: type 0 is an entity
            if (L.host && a[L.host.off + 8] == 0) ac.host = rd_field<uint32_t>(a, L.host);
            s->has_action = L.seq_id ? 1 : 0;
        }
        if (const uint8_t* l = parts[C_LOCO]) {
            s->jump_count = rd_field<uint8_t>(l, L.jump_count);
            s->last_jump_time = rd_field<int64_t>(l, L.last_jump);
            s->water_depth = rd_field<float>(l, L.water);
            s->can_swim = rd_field<uint8_t>(l, L.can_swim);
            s->can_dive = rd_field<uint8_t>(l, L.can_dive);
            s->has_jump = L.jump_count ? 1 : 0;
        }
        if (const uint8_t* ps = parts[C_PSTATE]) s->glider_time = rd_field<int64_t>(ps, L.glider_time);
        if (const uint8_t* pi = parts[C_PINPUT]) {
            const size_t n = g_client_actions.size();
            for (size_t i = 0; i < n; ++i) std::memcpy(&s->client_versions[i], pi + g_client_action_versions[i], 4);
            s->known |= 1u << KILN_PLAYERSTATE_KNOWN_CLIENT_ACTIONS;
        }
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        s->known = 0;
        s->has_action = s->has_jump = 0;
    }
}

// What a joined client has for a player it does not predict: the replicated actor. The actor flags and the running
// action are there; the locomotion state is derived the way the game derives it from those flags (0x1c5180).
uint64_t replicated_flags(const uint8_t* n) {
    return (rd_field<uint64_t>(n, L.na_state) | rd_field<uint64_t>(n, L.na_set)) & ~rd_field<uint64_t>(n, L.na_unset);
}

void read_replicated(uintptr_t world, KilnEntity e, KilnPlayerSnapshot* s) {
    const uint8_t* n = comp_of(world, C_NETACTOR, e);
    if (!n) return;
    __try {
        s->values[1] = replicated_flags(n);
        s->known |= 1u << 1;
        s->values[8] = rd_field<uint16_t>(n, L.na_trigger);
        s->known |= 1u << 8;
        KilnPlayerAction& ac = s->action;
        ac.sequence = rd_field<uint32_t>(n, L.na_seq);
        ac.trigger_time = rd_field<int64_t>(n, L.na_seq_time);
        ac.call_index = rd_field<uint8_t>(n, L.na_seq_call);
        ac.trigger = static_cast<uint16_t>(s->values[8]);
        ac.used_item = rd_field<uint32_t>(n, L.na_item);
        s->has_action = 1;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        s->known = 0;
        s->has_action = 0;
    }
}

// Whether an enemy is after the player (HasAggro), and the fight that comes of it (InCombat). Only the server's enemies
// set them. The prediction takes both off its own player at every step (actor_hasaggro_reset, actor_in_combat) and has no
// enemy to put them back, so there they are off in the middle of a fight; the copy the server sends of every player has
// them (docs/re/player-state.md "Who writes the actor flags").
void read_enemy_flags(uintptr_t client, KilnEntity e, KilnPlayerSnapshot* s) {
    if (!g_enemy_flags || !L.na_state || !(s->known & (1u << 1))) return;
    const uint8_t* n = comp_of(client, C_NETACTOR, e);
    if (!n) return;
    __try {
        s->values[1] = (s->values[1] & ~g_enemy_flags) | (replicated_flags(n) & g_enemy_flags);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
    }
}

// One player as this game's own client has it: its own player predicted, the others as the server sent them.
void read_on_client(const Worlds& w, KilnEntity e, uint32_t want, KilnPlayerSnapshot* s) {
    if (w.prediction && e == w.local) {
        s->world = KILN_PLAYERSTATE_PREDICTION;
        read_authoritative(w.prediction, e, want, s);
        read_enemy_flags(w.client, e, s);
    }
    if (!(s->known & (1u << 1))) {
        s->world = KILN_PLAYERSTATE_REPLICATED;
        read_replicated(w.client, e, s);
    }
}

void read_vitals(uintptr_t world, KilnEntity e, KilnPlayerSnapshot* s) {
    const uint8_t* a = comp_of(world, C_ATTR, e);
    if (!a || !L.v_health) return;
    __try {
        s->health = rd_field<uint16_t>(a, L.v_health);
        s->health_max = rd_field<uint16_t>(a, L.v_health_max);
        s->stamina = rd_field<uint16_t>(a, L.v_stamina);
        s->stamina_max = rd_field<uint16_t>(a, L.v_stamina_max);
        s->mana = rd_field<uint16_t>(a, L.v_mana);
        s->mana_max = rd_field<uint16_t>(a, L.v_mana_max);
        s->body_heat = rd_field<uint16_t>(a, L.v_heat);
        s->body_heat_max = rd_field<uint16_t>(a, L.v_heat_max);
        s->special = rd_field<uint16_t>(a, L.v_special);
        s->special_max = rd_field<uint16_t>(a, L.v_special_max);
        s->fog = rd_field<uint16_t>(a, L.v_fog);
        s->fog_max = rd_field<uint16_t>(a, L.v_fog_max);
        s->oxygen = rd_field<uint16_t>(a, L.v_oxygen);
        s->oxygen_max = rd_field<uint16_t>(a, L.v_oxygen_max);
        s->level = rd_field<uint16_t>(a, L.v_level);
        s->comfort = rd_field<uint8_t>(a, L.v_comfort);
        s->has_vitals = 1;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        s->has_vitals = 0;
    }
}

// How many buffs of each kind: the slot arrays of BuffContainer (a server-only component). thirst_and_hunger (0x5ddd0)
// keeps its own marker in a food slot while the player has eaten nothing; it is not food.
constexpr uint32_t kHungerMarker = 0x89cb0b34u;

void read_buff_counts(uintptr_t world, KilnEntity e, KilnPlayerSnapshot* s) {
    const uint8_t* p = comp_of(world, C_BUFFS, e);
    if (!p || !L.b_food) return;
    const auto count = [p, s](const Field& f, uint32_t n) -> uint8_t {
        if (!f) return 0;
        uint8_t c = 0;
        for (uint32_t i = 0; i < n; ++i) {
            uint32_t id = 0;
            if (!seh_copy(p + f.off + i * 12ull + 4, &id, 4) || !id) continue;
            if (id == kHungerMarker) s->hungry = 1;
            else ++c;
        }
        return c;
    };
    s->food_buffs = count(L.b_food, 4);
    s->buffs = add_bank_buff_count(e, count(L.b_buff, 16), buff_room());
    s->debuffs = count(L.b_debuff, 16);
    s->rested_buff = count(L.b_rested, 1);
    s->terrain_debuff = count(L.b_terrain, 1);
    s->has_buffs = 1;
}

// In a player base: the game's own build zones through kiln.build, refreshed once per call batch. Server world only.
std::array<KilnBuildBase, 64> g_bases{};
size_t g_base_count = 0;
bool g_bases_ok = false;

void refresh_bases() {
    g_bases_ok = false;
    g_base_count = 0;
    if (!g_build || !g_build->bases) return;
    for (KilnBuildBase& b : g_bases) b.size = sizeof b;
    size_t n = 0;
    const KilnResult rc = g_build->bases(g_bases.data(), g_bases.size(), &n);
    if (rc != KILN_OK && rc != KILN_ERR_BUFFER_TOO_SMALL) return;
    g_base_count = n < g_bases.size() ? n : g_bases.size();
    g_bases_ok = true;
}

bool position_of(uintptr_t world, KilnEntity e, double out[3]) {
    if (!F.get_transform) return false;
    const auto res = gf::world::getEntityTransform::call(g_owner, reinterpret_cast<void*>(world), e);
    if (!res.ok() || !res.value) return false;
    __try {
        const auto* t = static_cast<const int64_t*>(res.value);
        for (int i = 0; i < 3; ++i) out[i] = static_cast<double>(t[i]) / 4294967296.0;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void read_base_zone(uintptr_t world, KilnEntity e, KilnPlayerSnapshot* s) {
    s->in_base = 2;
    double p[3];
    if (!g_bases_ok || !position_of(world, e, p)) return;
    s->in_base = 0;
    for (size_t i = 0; i < g_base_count; ++i) {
        const KilnBuildBase& b = g_bases[i];
        if (std::abs(p[0] - b.center.x) <= b.half.x && std::abs(p[1] - b.center.y) <= b.half.y && std::abs(p[2] - b.center.z) <= b.half.z) {
            s->in_base = 1;
            return;
        }
    }
}

// ------------------------------------------------------------------------------------------------ the table ----
KilnResult KILN_CALL t_status(KilnPlayerStateStatus* out) {
    if (!out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    ensure();
    out->reflection = g_reflection;
    out->cancel = g_cancel;
    out->names = g_names;
    out->items = g_items;
    out->sources = g_resolved;
    out->client_hold = g_hold_ok;
    out->aim = (L.cam_pos && L.cam_rot) ? 1 : 0;
    out->scans = g_scans.load();
    out->entities_read = g_entities.load();
    std::snprintf(out->detail, sizeof out->detail, "%s", g_detail.c_str());
    return KILN_OK;
}

const Source* source_by_id(uint32_t id) {
    for (const Source& s : g_sources)
        if (s.id == id) return &s;
    return nullptr;
}

KilnResult KILN_CALL t_source_info(uint32_t id, KilnPlayerSourceInfo* out) {
    if (!out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    ensure();
    const Source* s = source_by_id(id);
    if (!s) return KILN_ERR_NOT_FOUND;
    out->id = s->id;
    out->kind = s->kind;
    out->count = static_cast<uint32_t>(s->entries.size());
    out->tier = s->tier;
    out->resolved = s->resolved;
    std::snprintf(out->component, sizeof out->component, "%s", kCompNames[s->comp]);
    std::snprintf(out->field, sizeof out->field, "%s", s->path);
    std::snprintf(out->enum_type, sizeof out->enum_type, "%s", s->enum_type);
    return KILN_OK;
}

KilnResult copy_text(const std::string& s, char* name, uint32_t capacity, uint32_t* len) {
    if (len) *len = static_cast<uint32_t>(s.size());
    if (!name || capacity == 0) return KILN_OK;
    const size_t n = s.size() < capacity - 1 ? s.size() : capacity - 1;
    std::memcpy(name, s.data(), n);
    name[n] = 0;
    return s.size() < capacity ? KILN_OK : KILN_ERR_BUFFER_TOO_SMALL;
}

KilnResult KILN_CALL t_enum_entry(uint32_t id, uint32_t index, uint64_t* value, char* name, uint32_t capacity, uint32_t* name_len) {
    ensure();
    const Source* s = source_by_id(id);
    if (!s) return KILN_ERR_NOT_FOUND;
    if (index >= s->entries.size()) return KILN_ERR_NOT_FOUND;
    if (value) *value = s->entries[index].value;
    return copy_text(s->entries[index].name, name, capacity, name_len);
}

KilnResult KILN_CALL t_scan(const KilnEntity* entities, uint32_t count, uint32_t want, KilnPlayerSnapshot* out) {
    if (!entities || !out) return KILN_ERR_INVALID_ARGUMENT;
    ensure();
    if (!g_reflection) return KILN_ERR_UNAVAILABLE;
    const Worlds w = worlds_here();
    if (!w.any()) return g_api->on_world_thread(KILN_WORLD_SERVER) || g_api->on_world_thread(KILN_WORLD_CLIENT) ? KILN_ERR_UNAVAILABLE : KILN_ERR_WRONG_THREAD;
    if (want & KILN_PLAYERSTATE_WANT_BASE_ZONE) {
        // the list changes when a flame altar is placed or removed: every few reads is plenty
        static uint32_t age = 0;
        if (!w.server) g_bases_ok = false;
        else if (!g_bases_ok || count == 1 || ++age >= 8) {
            age = 0;
            refresh_bases();
        }
    }
    const int64_t now = ecs_now(w.server ? w.server : w.client);
    for (uint32_t i = 0; i < count; ++i) {
        KilnPlayerSnapshot* s = &out[i];
        const uint32_t size = s->size;
        if (size < sizeof *s) return KILN_ERR_INVALID_ARGUMENT;
        std::memset(s, 0, sizeof *s);
        s->size = size;
        const KilnEntity e = entities[i];
        s->entity = e;
        s->in_base = 2;
        if (w.server) {
            s->world = KILN_PLAYERSTATE_SERVER;
            s->server_time = now;
            read_authoritative(w.server, e, want, s);
            if (want & KILN_PLAYERSTATE_WANT_VITALS) read_vitals(w.server, e, s);
            if (want & KILN_PLAYERSTATE_WANT_EXTRA) read_buff_counts(w.server, e, s);
            if (want & KILN_PLAYERSTATE_WANT_BASE_ZONE) read_base_zone(w.server, e, s);
        } else {
            s->server_time = now;
            read_on_client(w, e, want, s);
            if (want & KILN_PLAYERSTATE_WANT_VITALS) read_vitals(w.client, e, s);
        }
        if ((want & KILN_PLAYERSTATE_WANT_GROUND) && (s->known & (1u << 1)) && seeks_ground(w, e))
            s->known |= 1u << KILN_PLAYERSTATE_KNOWN_SEEKS_GROUND;
    }
    g_scans.fetch_add(1, std::memory_order_relaxed);
    g_entities.fetch_add(count, std::memory_order_relaxed);
    return KILN_OK;
}

uintptr_t read_world_here() {
    const Worlds w = worlds_here();
    return w.server ? w.server : w.client;
}

KilnResult slot_item_in(uintptr_t world, uint64_t slot, uint32_t* item, uint32_t* stack, uint32_t* pide) {
    const uint32_t inv = static_cast<uint32_t>(slot & 0xFFFFFFFFull);
    const uint32_t index = static_cast<uint32_t>((slot >> 32) & 0xFF);
    if (item) *item = 0;
    if (stack) *stack = 0;
    if (pide) *pide = 0;
    if (!inv || index >= 8) return KILN_ERR_NOT_FOUND;
    uint64_t size = 0;
    const uint8_t* p = comp_of(world, C_INV, inv, &size);
    if (!p || size < (index + 1) * 12ull) return KILN_ERR_NOT_FOUND;
    uint32_t rec[3] = {};
    if (!seh_copy(p + index * 12ull, rec, sizeof rec)) return KILN_ERR_INTERNAL;
    if (item) *item = rec[0];
    if (stack) *stack = rec[1];
    if (pide) *pide = rec[2];
    return KILN_OK;
}

KilnResult KILN_CALL t_selected_equipment(KilnEntity e, uint32_t mask, KilnPlayerEquipment* out) {
    if (!out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    ensure();
    const uintptr_t world = read_world_here();
    if (!world) return KILN_ERR_WRONG_THREAD;
    if (!L.slot_equipment) return KILN_ERR_UNAVAILABLE;
    const uint8_t* p = comp_of(world, C_SLOTS, e);
    if (!p) return KILN_ERR_NOT_FOUND;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    out->hotbar = -1;
    out->count = static_cast<uint32_t>(g_equip_names.size());
    if (!seh_copy(p + L.slot_equipment.off, out->slots, out->count * sizeof(uint64_t))) return KILN_ERR_INTERNAL;
    uint32_t bar[2] = {};
    __try {
        out->held_slot = rd_field<uint64_t>(p, L.slot_held_slot);
        out->held_item = rd_field<uint32_t>(p, L.slot_held_item);
        if (L.slot_hotbar) out->hotbar = rd_field<uint8_t>(p, L.slot_hotbar);
        if (L.slot_bars) std::memcpy(bar, p + L.slot_bars.off, sizeof bar);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return KILN_ERR_INTERNAL;
    }
    // In hand: what the running action uses, else the selected bar slot, 8 slots to each of the two bar inventories (0x1444a0).
    if (!out->held_slot && out->hotbar >= 0 && out->hotbar < 16) {
        const uint32_t inv = bar[out->hotbar >> 3], index = static_cast<uint32_t>(out->hotbar) & 7;
        out->held_slot = inv ? inv | (static_cast<uint64_t>(index) << 32) : 0;
        slot_item_in(world, out->held_slot, &out->held_item, nullptr, nullptr);
    }
    static_assert(KILN_PLAYERSTATE_SLOTS <= 32);
    for (uint32_t i = 0; i < out->count; ++i)
        if (mask & (1u << i)) slot_item_in(world, out->slots[i], &out->items[i], &out->stack[i], nullptr);
    return KILN_OK;
}

KilnResult KILN_CALL t_equipment(KilnEntity e, KilnPlayerEquipment* out) {
    return t_selected_equipment(e, UINT32_MAX, out);
}

// Kiln.Players can ask for only the slots it needs in Pre. The public v1 table still reads every slot.
struct SpellEquipmentApi {
    KilnServiceHeader header;
    decltype(&t_selected_equipment) read;
};
const SpellEquipmentApi kSpellEquipment = {{sizeof(SpellEquipmentApi), 1}, &t_selected_equipment};

KilnResult KILN_CALL t_equipment_slot_name(uint32_t index, char* name, uint32_t capacity, uint32_t* name_len) {
    ensure();
    if (index >= g_equip_names.size()) return KILN_ERR_NOT_FOUND;
    return copy_text(g_equip_names[index], name, capacity, name_len);
}

KilnResult KILN_CALL t_buffs(KilnEntity e, KilnPlayerBuff* out, uint32_t capacity, uint32_t* count) {
    if (!count) return KILN_ERR_INVALID_ARGUMENT;
    ensure();
    *count = 0;
    const Worlds w = worlds_here();
    const uintptr_t world = w.server ? w.server : w.client;
    if (!world) return KILN_ERR_WRONG_THREAD;
    if (!L.b_food) return KILN_ERR_UNAVAILABLE;
    const uint8_t* p = comp_of(world, C_BUFFS, e);
    if (!p) return KILN_ERR_NOT_FOUND;  // server-only component: a joined client has none
    const BuffGroupSpan groups[5] = {
        {L.b_food.off, 4, 0}, {L.b_buff.off, 16, 1}, {L.b_debuff.off, 16, 2}, {L.b_rested.off, 1, 3}, {L.b_terrain.off, 1, 4},
    };
    const auto copy_slot = [p](int64_t off, uint32_t rec[3]) {
        return seh_copy(p + off, rec, 12);
    };
    const auto fill_net = [world](uint32_t ent, KilnPlayerBuff* b) {
        if (const uint8_t* net = comp_of(world, C_BUFFNET, ent)) {
            __try {
                b->life_ns = rd_field<int64_t>(net, L.bn_life);
                b->end_ns = rd_field<int64_t>(net, L.bn_end);
                b->level = rd_field<uint32_t>(net, L.bn_level);
            } __except (EXCEPTION_EXECUTE_HANDLER) {
                b->end_ns = 0;
            }
        }
    };
    return read_merged_buffs(e, w.server != 0, w.server ? buff_room() : nullptr, groups, copy_slot, fill_net, out, capacity, count);
}

KilnResult KILN_CALL t_slot_item(uint64_t slot, uint32_t* item, uint32_t* stack, uint32_t* pide) {
    ensure();
    const uintptr_t world = read_world_here();
    return world ? slot_item_in(world, slot, item, stack, pide) : KILN_ERR_WRONG_THREAD;
}

// The game's name of an enum value (keen::ItemCategory 7 -> "Consumables"); "" when unknown.
void enum_name_of(const char* type, uint64_t value, char* out, size_t capacity) {
    out[0] = 0;
    Rec r;
    const uintptr_t t = type_named(type);
    if (!t || !resolve(t, &r) || r.kind != K_ENUM || !r.enums) return;
    for (uint32_t i = 0; i < r.count; ++i) {
        const uintptr_t e = r.enums + static_cast<uintptr_t>(i) * static_cast<uintptr_t>(T.enum_stride);
        uintptr_t np = 0;
        uint64_t nl = 0, v = 0;
        if (!rd(e, np) || !rd(e + 8, nl) || !rd(e + T.enum_value, v) || v != value) continue;
        std::snprintf(out, capacity, "%s", text(np, nl).c_str());
        return;
    }
}

const uint8_t* guarded_item(uint32_t id, void* registry) {
    if (!F.item_find) return nullptr;
    const auto res = gf::content::itemRegistryFind::call(g_owner, id, registry);
    return res.ok() ? static_cast<const uint8_t*>(res.value) : nullptr;
}
const uint8_t* guarded_buff(uint32_t id, void* registry) {
    if (!F.buff_find) return nullptr;
    const auto res = gf::gamedata::getBuffType::call(g_owner, id, registry);
    return res.ok() ? static_cast<const uint8_t*>(res.value) : nullptr;
}
const uint8_t* guarded_sub(void* registry, uint32_t sequence, uint8_t sub) {
    if (!F.sub_sequence) return nullptr;
    const auto res = gf::players::subSequence::call(g_owner, registry, sequence, sub);
    return res.ok() ? static_cast<const uint8_t*>(res.value) : nullptr;
}

// A keen::BlobString: {i32 offset from the field, u32 length}.
std::string blob_string(const uint8_t* field) {
    int32_t rel = 0;
    uint32_t len = 0;
    if (!seh_copy(field, &rel, 4) || !seh_copy(field + 4, &len, 4) || !rel || !len || len > 256) return {};
    return text(reinterpret_cast<uintptr_t>(field) + rel, len);
}

bool read_item_fields(const uint8_t* info, KilnPlayerItemInfo* out) {
    __try {
        out->category = rd_field<uint8_t>(info, L.item_category);
        out->ammunition = rd_field<uint8_t>(info, L.item_ammo);
        out->slot = rd_field<uint8_t>(info, L.item_slot);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

KilnResult KILN_CALL t_item_info(uint32_t item, KilnPlayerItemInfo* out) {
    if (!out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    ensure();
    if (!g_items) return KILN_ERR_UNAVAILABLE;
    const uintptr_t world = read_world_here();
    if (!world) return KILN_ERR_WRONG_THREAD;
    const uintptr_t registry = g_api->singleton(world, kstr("g38_items::ItemRegistry"));
    if (!registry) return KILN_ERR_UNAVAILABLE;
    const uint8_t* info = guarded_item(item, reinterpret_cast<void*>(registry));
    if (!info) return KILN_ERR_NOT_FOUND;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    out->id = item;
    out->buff_slot = 0xFFFFFFFFu;
    if (!read_item_fields(info, out)) return KILN_ERR_INTERNAL;
    if (L.item_buff) {
        uint8_t guid[16] = {};
        if (seh_copy(info + L.item_buff.off, guid, sizeof guid)) {
            bool zero = true;
            uint32_t h = 0x811c9dc5u;
            for (uint8_t b : guid) {
                zero &= b == 0;
                h = (h ^ b) * 0x1000193u;
            }
            out->buff = zero ? 0 : h;
        }
    }
    if (out->buff && L.buff_slot) {
        const uintptr_t buffs = g_api->singleton(world, kstr("BuffRegistry"));
        if (const uint8_t* bt = buffs ? guarded_buff(out->buff, reinterpret_cast<void*>(buffs)) : nullptr) {
            uint8_t slot = 0;
            if (seh_copy(bt + L.buff_slot.off, &slot, 1)) out->buff_slot = slot;
        }
    }
    enum_name_of("keen::ItemCategory", out->category, out->category_name, sizeof out->category_name);
    enum_name_of("keen::EquipmentSlotType", out->slot, out->slot_name, sizeof out->slot_name);
    enum_name_of("keen::AmmunitionType", out->ammunition, out->ammunition_name, sizeof out->ammunition_name);
    if (out->buff_slot != 0xFFFFFFFFu) enum_name_of("keen::BuffSlotType", out->buff_slot, out->buff_slot_name, sizeof out->buff_slot_name);
    const std::string name = blob_string(info + L.item_name.off);
    out->name_len = static_cast<uint32_t>(name.size());
    std::snprintf(out->name, sizeof out->name, "%s", name.c_str());
    return KILN_OK;
}

KilnResult KILN_CALL t_sequence_name(uint32_t sequence, uint32_t sub, char* name, uint32_t capacity, uint32_t* name_len) {
    ensure();
    if (!g_names) return KILN_ERR_UNAVAILABLE;
    const uintptr_t world = read_world_here();
    if (!world) return KILN_ERR_WRONG_THREAD;
    const uintptr_t registry = g_api->singleton(world, kstr("ActionSequenceRegistry"));
    if (!registry) return KILN_ERR_UNAVAILABLE;
    const uint8_t* s = guarded_sub(reinterpret_cast<void*>(registry), sequence, static_cast<uint8_t>(sub));
    if (!s) return KILN_ERR_NOT_FOUND;
    return copy_text(blob_string(s + L.sub_name.off), name, capacity, name_len);
}

bool guarded_reset(void* actor) {
    return F.action_reset && gf::players::actionReset::call(g_owner, actor).ok();
}

KilnResult KILN_CALL t_cancel_action(KilnEntity e, uint32_t sequence, int64_t trigger_time) {
    ensure();
    if (!g_cancel) return KILN_ERR_UNAVAILABLE;
    if (!g_api->on_world_thread(KILN_WORLD_SERVER)) return KILN_ERR_WRONG_THREAD;
    const uintptr_t world = g_api->world(KILN_WORLD_SERVER);
    if (!world) return KILN_ERR_UNAVAILABLE;
    const uint8_t* a = comp_of(world, C_ACTOR, e);
    if (!a) return KILN_ERR_NOT_FOUND;
    uint32_t cur = 0;
    int64_t time = 0;
    if (!seh_copy(a + L.seq_id.off, &cur, 4) || !seh_copy(a + L.seq_time.off, &time, 8)) return KILN_ERR_INTERNAL;
    if (cur != sequence || time != trigger_time) return KILN_ERR_NOT_FOUND;
    return guarded_reset(const_cast<uint8_t*>(a)) ? KILN_OK : KILN_ERR_INTERNAL;
}

// The updraft's pushes on a character (rules/updraft_math.h lifts)
bool guarded_lifts(uint8_t* impulses, uint64_t size, bool take, uint32_t* out) {
    __try {
        *out = kiln_updraft::lifts(impulses, size, g_lifts, g_hanging, take);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// Whether the actor runs one of the updraft's sequences (by the running sub-sequence's name in the game's data)
bool runs_updraft(uintptr_t world, const uint8_t* actor) {
    uint32_t sequence = 0;
    uint8_t part = 0;
    if (!actor || !seh_copy(actor + L.seq_id.off, &sequence, 4) || !sequence) return false;
    if (L.pb_sub && !seh_copy(actor + L.pb_sub.off, &part, 1)) return false;
    const uintptr_t registry = g_api->singleton(world, kstr("ActionSequenceRegistry"));
    const uint8_t* s = registry ? guarded_sub(reinterpret_cast<void*>(registry), sequence, part) : nullptr;
    return s && blob_string(s + L.sub_name.off).starts_with("Movement_Tool_HangGlider_Updraft");
}

KilnResult KILN_CALL t_updraft(KilnEntity e, uint32_t end, uint32_t* lifts, uint32_t* action) {
    ensure();
    if (!e || !lifts || !action) return KILN_ERR_INVALID_ARGUMENT;
    *lifts = 0, *action = 0;
    if (!g_cancel || !g_names || !g_lifts.stride || !g_hanging) return KILN_ERR_UNAVAILABLE;
    if (!g_api->on_world_thread(KILN_WORLD_SERVER)) return KILN_ERR_WRONG_THREAD;
    const uintptr_t world = g_api->world(KILN_WORLD_SERVER);
    if (!world) return KILN_ERR_UNAVAILABLE;
    const uint8_t* actor = comp_of(world, C_ACTOR, e);
    uint64_t size = 0;
    auto* impulses = const_cast<uint8_t*>(comp_of(world, C_IMPULSE, e, &size));
    if (!actor) return KILN_ERR_NOT_FOUND;
    if (impulses && !guarded_lifts(impulses, size, end != 0, lifts)) return KILN_ERR_INTERNAL;
    if (!runs_updraft(world, actor)) return KILN_OK;
    *action = 1;
    return !end || guarded_reset(const_cast<uint8_t*>(actor)) ? KILN_OK : KILN_ERR_INTERNAL;
}

// "Enemies nearby" (near_enemies.h): the creatures of one world, asked of the game.
struct NearGame {
    uintptr_t world;
    uint32_t faction_hash, enemy_hash;
    bool position(KilnEntity e, double at[3]) const { return position_of(world, e, at); }
    bool faction(KilnEntity e, uint8_t* out) const {
        alignas(16) uint8_t slice[48] = {};
        if (!gf::world::getComponent::call(g_owner, slice, reinterpret_cast<void*>(world), faction_hash, e).ok()) return false;
        PtrSize ps;
        std::memcpy(&ps, slice, sizeof ps);
        return ps.p && ps.size >= 1 && seh_copy(ps.p, out, 1);
    }
    bool enemy(KilnEntity e) const {
        const auto r = gf::world::getTemplateComponent::call(g_owner, reinterpret_cast<void*>(world), enemy_hash, e);
        return r.ok() && r.value;
    }
    int hostile(uint8_t faction) const {
        const auto r = gf::npcai::factionHostileValue::call(g_owner, near_enemies::kPlayerFaction, faction);
        return r.ok() ? (r.value ? 1 : 0) : -1;
    }
};

// Everyone with a Faction: on the server all of them (kiln.world's find), on a client those near the player (its find is
// the server world's alone; the bounded query reads the client world).
KilnResult creatures_near(const KilnWorldApi* world, bool client, uint32_t faction_hash, const double at[3], double radius,
                          std::vector<KilnEntity>* out) {
    uint32_t n = 0;
    out->resize(512);
    if (!client) {
        KilnResult rc = world->find(faction_hash, out->data(), static_cast<uint32_t>(out->size()), &n);
        if (rc == KILN_ERR_BUFFER_TOO_SMALL) {
            out->resize(n);
            rc = world->find(faction_hash, out->data(), n, &n);
        }
        out->resize(rc == KILN_OK ? n : 0);
        return rc;
    }
    std::vector<KilnObjectRef> refs(64);
    KilnEcsQueryRequest q{};
    q.size = sizeof q;
    q.world_kind = KILN_WORLD_CLIENT;
    q.flags = KILN_ECS_QUERY_BOUNDS;
    q.component_count = 1;
    q.components = &faction_hash;
    q.center = {at[0], at[1], at[2]};
    q.radius = radius;
    KilnResult rc = KILN_ERR_UNAVAILABLE;
    for (int attempt = 0; attempt < 3; ++attempt) {  // short buffer, or somebody came or went during the walk
        rc = world->ecs_query(g_owner, &q, refs.data(), static_cast<uint32_t>(refs.size()), &n, nullptr);
        if (rc == KILN_ERR_BUFFER_TOO_SMALL) refs.resize(n + 16);
        else if (rc != KILN_WORLD_ERR_CHANGED) break;
    }
    out->clear();
    if (rc != KILN_OK) return rc;
    for (uint32_t i = 0; i < n; ++i) out->push_back(refs[i].entity);
    return KILN_OK;
}

KilnResult KILN_CALL t_enemies_near(KilnEntity player, double reach, KilnNearEnemy* out, uint32_t capacity, uint32_t* count) {
    if (count) *count = 0;
    if (!player || !count || (capacity && !out) || !std::isfinite(reach) || reach <= 0 || reach > 1e6) return KILN_ERR_INVALID_ARGUMENT;
    const Worlds w = worlds_here();
    const uintptr_t world = w.server ? w.server : w.client;
    if (!world)
        return g_api->on_world_thread(KILN_WORLD_SERVER) || g_api->on_world_thread(KILN_WORLD_CLIENT) ? KILN_ERR_UNAVAILABLE
                                                                                                    : KILN_ERR_WRONG_THREAD;
    if (!F.get_component || !F.get_transform || !gf::world::getTemplateComponent::is_resolved() ||
        !gf::npcai::factionHostileValue::is_resolved())
        return KILN_ERR_UNAVAILABLE;
    const auto* world_api = static_cast<const KilnWorldApi*>(g_api->service(kstr(KILN_WORLD_SERVICE), KILN_WORLD_VERSION));
    if (!world_api || world_api->header.size < offsetof(KilnWorldApi, ecs_query) + sizeof(world_api->ecs_query)) return KILN_ERR_UNAVAILABLE;
    double at[3];
    const bool predicted = !w.server && player == w.local && w.prediction && position_of(w.prediction, player, at);
    if (!predicted && !position_of(world, player, at)) return KILN_ERR_NOT_FOUND;
    NearGame game{world, fnv1a("keen::ecs::Faction"), fnv1a("keen::ecs::Enemy01BehaviorState")};
    std::vector<KilnEntity> ids;
    if (creatures_near(world_api, !w.server, game.faction_hash, at, near_enemies::ball(reach), &ids) != KILN_OK) return KILN_ERR_UNAVAILABLE;
    if (!near_enemies::collect(game, ids.data(), static_cast<uint32_t>(ids.size()), player, at, reach, out, capacity, count)) {
        *count = 0;
        return KILN_ERR_UNAVAILABLE;
    }
    return *count > capacity ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}

bool guarded_trigger(void* out, void* ai, const EntityTime* who, uint32_t seq, uint16_t trigger, uint8_t input) {
    return F.trigger && gf::abilities::triggerSequence::call(g_owner, out, ai, const_cast<EntityTime*>(who), seq, trigger, input).ok();
}

KilnResult KILN_CALL t_lab_use_item(KilnEntity e, uint32_t sequence, uint32_t trigger, uint32_t input, uint64_t slot, uint32_t item) {
    ensure();
    if (!g_lab || !F.trigger || !L.ctx_used_item || !L.ctx_used_slot) return KILN_ERR_UNAVAILABLE;
    if (!g_api->on_world_thread(KILN_WORLD_SERVER)) return KILN_ERR_WRONG_THREAD;
    const uintptr_t world = g_api->world(KILN_WORLD_SERVER);
    uint8_t* ai = world ? const_cast<uint8_t*>(comp_of(world, C_AINPUT, e)) : nullptr;
    if (!ai) return KILN_ERR_NOT_FOUND;
    alignas(8) uint8_t out[0x18] = {};
    const EntityTime who{e, 0, ecs_now(world)};
    if (!guarded_trigger(out, ai, &who, sequence, static_cast<uint16_t>(trigger), static_cast<uint8_t>(input))) return KILN_ERR_INTERNAL;
    __try {
        std::memcpy(ai + L.ctx_used_slot.off, &slot, sizeof slot);
        std::memcpy(ai + L.ctx_used_item.off, &item, sizeof item);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return KILN_ERR_INTERNAL;
    }
    return KILN_OK;
}

// ------------------------------------------------------------------------------- holding client actions ----
// The game copies each player's queued client input into PlayerInput inside the sim step (players/InputApply, 0x600ff0
// on server 26430253), after Kiln's Pre and right before DeliverEvents and every program. A new version runs in the
// step it arrives in, so Pre only ever sees versions that already ran: marking one consumed there changes nothing.
// While a listener holds, Kiln looks again at the start of DeliverEvents. That is after the input copy (and after a
// version a mod writes in Pre or in a detour of the copy) and before any program. A new version of a cancelable action
// is hidden for one step: PlayerInput's copy shows the consumed version, so the game's program sees nothing new, and
// the action's bytes are kept. The listener answers in the next Pre. At the start of the next DeliverEvents a released
// action gets its bytes back and the program runs it; a canceled one is marked consumed, the way the game ignores an
// old version, and never runs. ServerConsumedPlayerInput (which the client gets back) does not move while one is held.
constexpr uint32_t kHeldBytes = sizeof(KilnPlayerHeldAction::payload);
static_assert(kHeldBytes == kHeldPayload, "held_inputs.h keeps a KilnPlayerHeldAction payload");
constexpr uint32_t kHoldStale = 8;  // DeliverEvents calls without a hold() before holding ends by itself

// What is held, and for whom (held_inputs.h): the server world's thread only, like everything below. Since
// 0.2.0-dev.29 each held action keeps its holder (the server world, its session, the player's connection): an answer
// is applied only to that holder, and a world's stop drops what it held.
HeldInputs g_inputs;
// Who holds what: client_action_hold's wildcard lease and client_action_interest's selective ones (client_leases.h).
kiln::playerstate::ClientLeases g_leases{kHoldStale};
std::vector<ActionLayout> g_layouts;  // g_client_actions' offsets for held_inputs.h (built at the first hold point)
std::atomic<uint64_t> g_world_session{1};  // +1 at every server world start and stop (a world at the old address is another)
const KilnPlayersApi* g_players = nullptr;   // the player's connection of a held action (ready())

bool holdable(const ClientAction& a) {
    return g_hold_ok && a.consumed >= 0 && a.version >= a.offset && a.bytes >= a.version - a.offset + 4 && a.bytes <= kHeldBytes;
}

// The game behind held_inputs.h at one hold point.
struct HoldPorts {
    uintptr_t world;
    uint8_t* input(uint32_t e) const { return const_cast<uint8_t*>(comp_of(world, C_PINPUT, e)); }
    uint8_t* consumed(uint32_t e) const { return const_cast<uint8_t*>(comp_of(world, C_CONSUMED, e)); }
    // Who e is now: a player id (1..1023) is its in-game connection as kiln.players knows it (no record, not in game:
    // no holder); any other entity is the world's alone while it has a PlayerInput.
    bool owner(uint32_t e, HeldOwner* out) const {
        *out = HeldOwner{world, g_world_session.load(std::memory_order_relaxed), 0, 0};
        if (e >= 1 && e <= 1023) {
            if (!g_players || !g_players->get) return false;
            KilnPlayer pl{};
            pl.size = sizeof pl;
            if (g_players->get(e, &pl) != KILN_OK || pl.state != KILN_PLAYER_IN_GAME) return false;
            out->player = pl.handle ? pl.handle : 0x100000000ull | pl.slot;
            out->joined = pl.joined_step;
            return true;
        }
        return comp_of(world, C_PINPUT, e) != nullptr;
    }
    bool copy(void* dst, const void* src, size_t n) const { return seh_copy(src, dst, n); }
};

void hold_check(uintptr_t storage) {
    if ((g_inputs.empty() && g_leases.empty()) || g_storage < 0) return;
    const uintptr_t world = storage - static_cast<uintptr_t>(g_storage);
    if (world != g_api->world(KILN_WORLD_SERVER) || !g_api->on_world_thread(KILN_WORLD_SERVER)) return;
    if (g_leases.age() > 0)
        PSW("client actions: a listener did not renew its hold for %u steps; what it held runs, and holding for it stops", kHoldStale);
    if (g_layouts.size() != g_client_actions.size()) {
        g_layouts.clear();
        for (const ClientAction& a : g_client_actions) g_layouts.push_back(ActionLayout{a.offset, a.version, a.consumed, a.bytes});
    }
    HoldPorts p{world};
    const uint64_t foreign = g_inputs.stats.foreign_owner;
    g_inputs.hold_point(p, g_layouts, g_leases, [](uint32_t i) { return i < g_client_actions.size() && holdable(g_client_actions[i]); });
    if (g_inputs.stats.foreign_owner != foreign)
        PSW("client actions: %llu held action(s) dropped unapplied: their player left or another took the entity id (%llu so far)",
            static_cast<unsigned long long>(g_inputs.stats.foreign_owner - foreign),
            static_cast<unsigned long long>(g_inputs.stats.foreign_owner));
}

// The server world stops (its own thread, still intact) or the next one starts: what was held for this one goes.
void KILN_CALL on_world_event(const KilnWorldEvent* e, void*) {
    if (e->kind != KILN_WORLD_SERVER || (e->event != KILN_WORLD_STOPPING && e->event != KILN_WORLD_STARTED)) return;
    g_world_session.fetch_add(1);
    if (e->event != KILN_WORLD_STOPPING) return;
    const size_t held = g_inputs.size();
    g_inputs.world_stopped(g_leases);
    if (held) PSI("client actions: the server world stopped: %zu held action(s) dropped unapplied, leases ended", held);
}

// The hold on a player's own Hide settings (gear_visibility.cpp) works at the same point: a joined client's settings are
// copied into PlayerInput by InputApply and from there into PlayerState by the game's own program, every step.
void settings_hold(uintptr_t storage) {
    if (!gear::holds_active() || g_storage < 0) return;
    const uintptr_t world = storage - static_cast<uintptr_t>(g_storage);
    if (world != g_api->world(KILN_WORLD_SERVER) || !g_api->on_world_thread(KILN_WORLD_SERVER)) return;
    gear::hold_point(world);
}

// DeliverEvents(storage): SimStep's call right after InputApply. Every register argument goes through untouched.
void on_deliver_events_before(gf::gameplay::deliverEvents::BeforeEvent& ev) {
    try {
        hold_check(reinterpret_cast<uintptr_t>(ev.storage));
    } catch (...) {
        // out of memory: the game runs on unheld
    }
    try {
        settings_hold(reinterpret_cast<uintptr_t>(ev.storage));
    } catch (...) {
        // out of memory: the player's own Hide settings apply this step
    }
}

KilnResult KILN_CALL t_client_action_hold(const KilnEntity* entities, uint32_t count) {
    ensure();
    if (!g_hold_ok) return KILN_ERR_UNAVAILABLE;
    if (!g_api->on_world_thread(KILN_WORLD_SERVER)) return KILN_ERR_WRONG_THREAD;
    if (count && !entities) return KILN_ERR_INVALID_ARGUMENT;
    try {
        g_leases.set_wildcard(entities, count);
        g_inputs.forget_passed_unless(g_leases);
    } catch (...) {
        g_leases.set_wildcard(nullptr, 0);
        return KILN_ERR_INTERNAL;
    }
    return KILN_OK;
}

// since 0.2.0-dev.29: one owner's selective lease (kiln_playerstate.h)
KilnResult KILN_CALL t_client_action_interest(KilnOwner owner, const KilnEntity* entities, uint32_t entity_count, const uint32_t* actions,
                                              uint32_t action_count) {
    ensure();
    if (!g_hold_ok) return KILN_ERR_UNAVAILABLE;
    if (!g_api->on_world_thread(KILN_WORLD_SERVER)) return KILN_ERR_WRONG_THREAD;
    try {
        if (!g_leases.set(owner, entities, entity_count, actions, action_count)) return KILN_ERR_INVALID_ARGUMENT;
        g_inputs.forget_passed_unless(g_leases);
    } catch (...) {
        g_leases.set(owner, nullptr, 0, nullptr, 0);
        return KILN_ERR_INTERNAL;
    }
    return KILN_OK;
}

KilnResult KILN_CALL t_client_action_held(KilnPlayerHeldAction* out, uint32_t capacity, uint32_t* count) {
    if (!count) return KILN_ERR_INVALID_ARGUMENT;
    *count = 0;
    if (!g_hold_ok) return KILN_ERR_UNAVAILABLE;
    if (!g_api->on_world_thread(KILN_WORLD_SERVER)) return KILN_ERR_WRONG_THREAD;
    KilnResult rc = KILN_OK;
    g_inputs.list([&](const HeldInputs::Held& h) {
        if (*count >= capacity || !out) return rc = KILN_ERR_BUFFER_TOO_SMALL, false;
        KilnPlayerHeldAction& o = out[*count];
        if (o.size < sizeof o) return rc = KILN_ERR_INVALID_ARGUMENT, false;
        o.entity = h.entity;
        o.index = h.index;
        o.version = h.version;
        o.bytes = h.index < g_client_actions.size() ? g_client_actions[h.index].bytes : 0;
        o.reserved = 0;
        std::memset(o.payload, 0, sizeof o.payload);
        std::memcpy(o.payload, h.bytes.data(), o.bytes);
        ++*count;
        return true;
    });
    return rc;
}

KilnResult KILN_CALL t_client_action_decide(KilnEntity e, uint32_t index, uint32_t version, uint32_t cancel) {
    if (!g_hold_ok) return KILN_ERR_UNAVAILABLE;
    if (!g_api->on_world_thread(KILN_WORLD_SERVER)) return KILN_ERR_WRONG_THREAD;
    return g_inputs.decide(e, index, version, cancel != 0) ? KILN_OK : KILN_ERR_NOT_FOUND;
}

KilnResult KILN_CALL t_client_action_info(uint32_t index, KilnPlayerClientAction* out) {
    if (!out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    ensure();
    if (index >= g_client_actions.size()) return KILN_ERR_NOT_FOUND;
    const ClientAction& a = g_client_actions[index];
    out->index = index;
    out->bytes = a.bytes;
    out->cancelable = holdable(a);
    std::snprintf(out->name, sizeof out->name, "%s", a.name.c_str());
    return KILN_OK;
}

KilnResult KILN_CALL t_client_action_bytes(KilnEntity e, uint32_t index, void* out, uint32_t capacity, uint32_t* bytes) {
    ensure();
    if (index >= g_client_actions.size()) return KILN_ERR_NOT_FOUND;
    const uintptr_t world = read_world_here();
    if (!world) return KILN_ERR_WRONG_THREAD;
    const ClientAction& a = g_client_actions[index];
    if (bytes) *bytes = a.bytes;
    if (!out || capacity < a.bytes) return KILN_ERR_BUFFER_TOO_SMALL;
    const uint8_t* pi = comp_of(world, C_PINPUT, e);
    if (!pi) return KILN_ERR_NOT_FOUND;
    return seh_copy(pi + a.offset, out, a.bytes) ? KILN_OK : KILN_ERR_INTERNAL;
}

// A version seen in Pre without a hold has already run (see "holding client actions"): only a held one can be canceled.
KilnResult KILN_CALL t_client_action_cancel(KilnEntity e, uint32_t index) {
    ensure();
    if (index >= g_client_actions.size()) return KILN_ERR_NOT_FOUND;
    if (!holdable(g_client_actions[index])) return KILN_ERR_UNAVAILABLE;
    if (!g_api->on_world_thread(KILN_WORLD_SERVER)) return KILN_ERR_WRONG_THREAD;
    return g_inputs.cancel_any(e, index) ? KILN_OK : KILN_ERR_NOT_FOUND;
}

KilnEntity KILN_CALL t_local_player() {
    return client_player();
}

KilnResult KILN_CALL t_aim(KilnEntity e, KilnPlayerAim* out) {
    if (!out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    ensure();
    if (!L.cam_pos || !L.cam_rot) return KILN_ERR_UNAVAILABLE;
    const Worlds w = worlds_here();
    uintptr_t world = w.server;
    uint32_t which = KILN_PLAYERSTATE_SERVER;
    if (!world && w.prediction && e == w.local) {
        world = w.prediction;
        which = KILN_PLAYERSTATE_PREDICTION;
    }
    if (!world) return w.any() ? KILN_ERR_NOT_FOUND : KILN_ERR_WRONG_THREAD;
    const uint8_t* pi = comp_of(world, C_PINPUT, e);
    if (!pi) return KILN_ERR_NOT_FOUND;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    out->world = which;
    float q[4] = {};
    if (!seh_copy(pi + L.cam_pos.off, out->position, sizeof out->position) || !seh_copy(pi + L.cam_rot.off, q, sizeof q))
        return KILN_ERR_INTERNAL;
    const float len2 = q[0] * q[0] + q[1] * q[1] + q[2] * q[2] + q[3] * q[3];
    if (!(len2 > 0.25f && len2 < 4.0f)) return KILN_ERR_NOT_FOUND;  // zeros, or not a rotation
    // A player entity starts with the camera at the world's origin, unrotated (lab: a spawned 1_Player): no client has
    // sent one yet. No real camera sits exactly at (0, 0, 0).
    if (out->position[0] == 0 && out->position[1] == 0 && out->position[2] == 0) return KILN_ERR_NOT_FOUND;
    std::memcpy(out->orientation, q, sizeof q);
    if (L.cam_dist) seh_copy(pi + L.cam_dist.off, &out->distance, 4);
    if (L.cam_fov) seh_copy(pi + L.cam_fov.off, &out->fov_y, 4);
    out->server_time = ecs_now(world);
    return KILN_OK;
}

KilnResult KILN_CALL t_attributes_field(uint32_t index, KilnPlayerAttributeField* out) {
    if (!out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    ensure();
    if (!g_reflection && g_attr_fields.empty()) return KILN_ERR_UNAVAILABLE;
    if (index >= g_attr_fields.size()) return KILN_ERR_NOT_FOUND;
    const AttrField& a = g_attr_fields[index];
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    out->offset = a.offset;
    out->width = a.width;
    out->kind = a.kind;
    std::snprintf(out->name, sizeof out->name, "%s", a.name.c_str());
    return KILN_OK;
}

KilnResult KILN_CALL t_attributes_bytes(KilnEntity e, void* out, uint32_t capacity, uint32_t* bytes, uint32_t* which) {
    if (bytes) *bytes = 0;
    if (which) *which = 0;
    if (!out && capacity) return KILN_ERR_INVALID_ARGUMENT;
    ensure();
    if (!g_reflection) return KILN_ERR_UNAVAILABLE;
    const Worlds w = worlds_here();
    const uintptr_t world = w.server ? w.server : w.client;
    if (!world) return w.any() ? KILN_ERR_NOT_FOUND : KILN_ERR_WRONG_THREAD;
    uint64_t size = 0;
    const uint8_t* p = comp_of(world, C_ATTR, e, &size);
    if (!p || size == 0 || size > (1u << 16)) return KILN_ERR_NOT_FOUND;
    if (bytes) *bytes = static_cast<uint32_t>(size);
    if (which) *which = w.server ? KILN_PLAYERSTATE_SERVER : KILN_PLAYERSTATE_REPLICATED;
    if (size > capacity) return KILN_ERR_BUFFER_TOO_SMALL;
    return seh_copy(p, out, static_cast<size_t>(size)) ? KILN_OK : KILN_ERR_INTERNAL;
}

static_assert(sizeof(KilnPlayerAim) == 64);
static_assert(sizeof(KilnNearEnemy) == 40 && offsetof(KilnNearEnemy, position) == 8 && offsetof(KilnNearEnemy, distance) == 32);
static_assert(sizeof(KilnPlayerAttributeField) == 80);
static_assert(sizeof(KilnPlayerInputSession) == 32 && sizeof(KilnPlayerInputSample) == 64);
static_assert(sizeof(KilnPlayerGearVisibility) == 16 && sizeof(KilnPlayerGearWriteResult) == 56);
static_assert(sizeof(KilnPlayerSnapshot) == 544 && sizeof(KilnPlayerClientAction) == 64 && sizeof(KilnPlayerItemInfo) == 288 && sizeof(KilnPlayerEquipment) == 408 &&
              sizeof(KilnPlayerBuff) == 40 && sizeof(KilnPlayerStateStatus) == 200 && sizeof(KilnPlayerSourceInfo) == 216 &&
              sizeof(KilnPlayerHeldAction) == 184);

const KilnPlayerStateApi kTable = {
    {sizeof(KilnPlayerStateApi), KILN_PLAYERSTATE_VERSION},
    &t_status,
    &t_source_info,
    &t_enum_entry,
    &t_scan,
    &t_equipment,
    &t_equipment_slot_name,
    &t_buffs,
    &t_slot_item,
    &t_item_info,
    &t_sequence_name,
    &t_cancel_action,
    &t_lab_use_item,
    &t_local_player,
    &t_client_action_info,
    &t_client_action_bytes,
    &t_client_action_cancel,
    &t_client_action_hold,
    &t_client_action_held,
    &t_client_action_decide,
    &t_aim,                     // since 0.2.0-dev.27
    &t_client_action_interest,  // since 0.2.0-dev.29
    &t_attributes_field,        // since 0.2.0-dev.32.37
    &t_attributes_bytes,
    &input::fields,
    &input::session,
    &input::read,
    &gear::read,                // since dev.33
    &gear::write,
    &gear::release,             // since 0.2.0-dev.33.4
    &gear::auto_collect,        // since 1.0
    &gear::set_auto_collect,
    &t_updraft,                 // since 1.0
    &t_enemies_near,            // since 1.0
};

void constant(const char* name, int64_t* out) {
    int64_t v = 0;
    if (g_api->constant(kstr(name), &v) == KILN_OK) *out = v;
}

}  // namespace

void main(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
    if (api->feature(kstr("players.reflection"))) {
        F.type_by_hash = gf::content::typeByHash::is_resolved();
        constant("players/type.qname", &T.qname);
        constant("players/type.inner", &T.inner);
        constant("players/type.size", &T.size);
        constant("players/type.count", &T.count);
        constant("players/type.kind", &T.kind);
        constant("players/type.fields", &T.fields);
        constant("players/type.enum_values", &T.enums);
        constant("players/field.stride", &T.field_stride);
        constant("players/field.type", &T.field_type);
        constant("players/field.offset", &T.field_offset);
        constant("players/enum.stride", &T.enum_stride);
        constant("players/enum.value", &T.enum_value);
    }
    F.get_component = gf::world::getComponent::is_resolved();
    F.get_transform = gf::world::getEntityTransform::is_resolved();
    F.item_find = gf::content::itemRegistryFind::is_resolved();
    F.buff_find = gf::gamedata::getBuffType::is_resolved();
    if (api->feature(kstr("players.action_cancel"))) F.action_reset = gf::players::actionReset::is_resolved();
    if (api->feature(kstr("players.sequence_names"))) F.sub_sequence = gf::players::subSequence::is_resolved();
    // Client actions can be refused only before the step's programs run (see "holding client actions").
    if (api->feature(kstr("players.client_action_hold")) && gf::gameplay::deliverEvents::is_resolved()) {
        auto sub = gf::gameplay::deliverEvents::before(g_owner, &on_deliver_events_before, 0, 0, "gameplay/DeliverEvents");
        g_hold_ok = static_cast<bool>(sub);
        if (g_hold_ok) (void)sub.detach();
        else PSW("subscribing gameplay.deliverEvents failed (%d): client actions can be seen but not canceled",
                 static_cast<int>(sub.status()));
    }
    F.trigger = gf::abilities::triggerSequence::is_resolved();
    constant("world.storage", &g_storage);
    constant("storage.clock", &g_clock);
    constant("storage.clock_period", &g_period);
    char lab[8] = {};
    g_lab = GetEnvironmentVariableA("KILN_PLAYERSTATE_LAB", lab, sizeof lab) > 0 && lab[0] == '1';
    if (g_lab) PSW("KILN_PLAYERSTATE_LAB is set: lab_use_item is on. Never set this on a real server");
    api->register_service(owner, kstr(KILN_PLAYERSTATE_SERVICE), &kTable);
    api->register_service(owner, kstr("kiln.internal.spell_equipment"), &kSpellEquipment);
}

void ready() {
    g_build = static_cast<const KilnBuildApi*>(g_api->service(kstr(KILN_BUILD_SERVICE), KILN_BUILD_VERSION));
    g_client = static_cast<const KilnClientApi*>(g_api->service(kstr(KILN_CLIENT_SERVICE), KILN_CLIENT_VERSION));
    g_players = static_cast<const KilnPlayersApi*>(g_api->service(kstr(KILN_PLAYERS_SERVICE), KILN_PLAYERS_VERSION));
    (void)buff_room();
    input::ready(g_api, g_owner);
    gear::set_hold_point(g_hold_ok && F.get_component && g_storage >= 0);
    gear::ready(g_api, g_owner);
    if (g_hold_ok) {
        KilnHandle h = 0;
        if (g_api->subscribe_world(g_owner, &on_world_event, nullptr, &h) != KILN_OK)
            PSW("client actions: no world events: held actions are not dropped at a world's stop (their holder check still applies)");
    }
}

// kiln.players' gameplay flag (since 0.2.0-dev.32.17; players.cpp, the server world's Pre). The first call resolves the
// reflection, as every kiln.playerstate read does.
int gameplay_ready(uintptr_t world, KilnEntity entity) {
    ensure();
    return gameplay_of(world, entity);
}

bool gameplay_known(std::string* why) {
    ensure();
    if (L.gameplay) return true;
    if (why) {
        if (!F.type_by_hash || !F.get_component) *why = "the game's reflection (players.reflection) or GetComponent did not resolve on this build";
        else *why = "this build's reflection has no keen::ecs::PlayerInput.fromClientIsReadyForGameplay (a one-byte bool)";
    }
    return false;
}

uint8_t* player_input_bytes(uintptr_t world, KilnEntity entity, uint64_t* size) {
    if (size) *size = 0;
    if (!world || !entity || !g_api || !F.get_component) return nullptr;
    ensure();  // the component hashes come from the game's reflection, resolved once
    if (g_comp_hash[C_PINPUT] == 0) return nullptr;
    return const_cast<uint8_t*>(comp_of(world, C_PINPUT, entity, size));
}

KilnResult read_player_state_mask(KilnEntity entity, uint32_t component_size, uint64_t mask_offset, uint32_t* out_mask, uint32_t* out_world) {
    if (!entity || !out_mask || !out_world) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_api || !F.get_component) return KILN_ERR_UNAVAILABLE;
    const bool on_server = g_api->on_world_thread(KILN_WORLD_SERVER);
    const bool on_client = !on_server && g_api->on_world_thread(KILN_WORLD_CLIENT);
    if (!on_server && !on_client) return KILN_ERR_WRONG_THREAD;

    ensure();  // resolves the component hashes even when gear visibility is the first player-state read
    const Worlds w = worlds_here();
    uintptr_t world = 0;
    uint32_t kind = KILN_PLAYERSTATE_SERVER;
    if (w.server) {
        world = w.server;
        kind = KILN_PLAYERSTATE_SERVER;
    } else if (w.client) {
        if (entity == w.local && w.prediction) {
            world = w.prediction;
            kind = KILN_PLAYERSTATE_PREDICTION;
        } else {
            world = w.client;
            kind = KILN_PLAYERSTATE_REPLICATED;
        }
    } else {
        return KILN_ERR_NOT_FOUND;
    }

    uint64_t size = 0;
    const uint8_t* p = comp_of(world, C_PSTATE, entity, &size);
    if (!p && kind == KILN_PLAYERSTATE_PREDICTION && w.client) {
        kind = KILN_PLAYERSTATE_REPLICATED;
        p = comp_of(w.client, C_PSTATE, entity, &size);
    }
    if (!p || size != component_size || mask_offset > size || sizeof(uint32_t) > size - mask_offset) return KILN_ERR_NOT_FOUND;
    uint32_t value = 0;
    if (!seh_copy(p + mask_offset, &value, sizeof value)) return KILN_ERR_INTERNAL;
    *out_mask = value;
    *out_world = kind;
    return KILN_OK;
}

}  // namespace kiln::playerstate
