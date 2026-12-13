// SPDX-License-Identifier: MIT
// gate: binder playerState (scoped action holds in the game's input producer and consumers)
// gate: raw-function checked playerHolds mid-sites use live program frames and paired Build*Next instruction pointers to skip held actions
#include <windows.h>

#include <atomic>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string_view>

#include "../../core/src/entity_stamp.h"
#include "../../core/src/owners_internal.h"
#include "../../core/src/player_input_bits.h"
#include "action_holds.h"
#include "action_holds_link.h"
#include "action_holds_state.h"
#include "game_functions/world.g.h"
#include "kiln_hook.hpp"
#include "player_input.h"
#include "services/kiln_client.h"
#include "services/kiln_labbot.h"
#include "services/kiln_player_action_holds.h"
#include "services/kiln_types.h"
#include "services/kiln_world.h"

namespace kiln::actionholds {
namespace {

static_assert(Move == KILN_PLAYER_HOLD_MOVEMENT && Glide == KILN_PLAYER_HOLD_GLIDER &&
              Dodge == KILN_PLAYER_HOLD_DODGE && Build == KILN_PLAYER_HOLD_BUILDING);

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnOwnersInternalApi* g_owners = nullptr;
const KilnClientApi* g_client = nullptr;
const KilnWorldApi* g_world = nullptr;
const KilnPlayersApi* g_players = nullptr;
int64_t g_storage_kind = -1, g_world_storage = -1;
uint32_t g_installed = 0;
const char* g_setup_reason = "player hold gates are not initialized";
MidHook2 g_frame, g_movement, g_glider;
enum BuildingProgram { Blueprint, Prop, Dismantle, Undo, BuildingPrograms };
MidHook2 g_building[BuildingPrograms];
uintptr_t g_building_next[BuildingPrograms]{};

std::mutex g_mutex;
Holds g_holds;
std::atomic<bool> g_active{false}; // any hold or key waiting for a physical release
std::atomic<bool> g_server_active{false};
std::atomic<KilnPlayerHoldsPeer> g_peer_mask{nullptr};
std::atomic<KilnOwner> g_bridge{0};
Projection g_projection;
uint64_t g_client_link = 0;
bool g_projecting = false;
constexpr size_t kPlayers = KILN_PLAYERS_MAX_SLOTS;
std::array<Confirmation, kPlayers> g_confirmed;
struct Keys {
    PlayerKey player;
    InputRearm input;
};
std::array<std::array<Keys, kPlayers>, KILN_WORLD_KINDS> g_keys;
uint32_t g_rearming = 0;

struct FrameLayout {
    size_t raw_slot = 0, consumed_slot = 0, job = 0, slice_storage = 0;
    size_t digital_input = 0, logical_states = 0;
    size_t cursor_slot = 0, building_item = 0, dismantle_method = 0;
    uint8_t no_dismantle = 0;
    uint64_t move = 0, glide = 0, dodge = 0, edges = 0;
    uint64_t building = 0, building_primary = 0, building_context = 0;
};
FrameLayout g_layout;

KilnStr str(const char* s) { return {s, std::strlen(s)}; }

template <class T> const T* service(const char* name, uint32_t version, size_t need) {
    const auto* table = static_cast<const T*>(g_api->service(str(name), version));
    return table && table->header.size >= need ? table : nullptr;
}

bool layout_constant(const char* name, size_t& offset) {
    int64_t value = -1;
    if (g_api->constant(str(name), &value) != KILN_OK || value < 0 || value > 4096) return false;
    offset = static_cast<size_t>(value);
    return true;
}

bool type_info(const KilnTypesApi& types, const KilnType* type, KilnTypeInfo& info) {
    info.size = sizeof info;
    return type && types.type_info(type, &info) == KILN_OK;
}

bool field(const KilnTypesApi& types, const KilnType* type, std::string_view name, KilnTypeField& found,
           KilnTypeInfo& member) {
    for (unsigned depth = 0; type && depth < 8; ++depth) {
        KilnTypeInfo info{};
        if (!type_info(types, type, info)) return false;
        for (uint32_t i = 0; info.kind == KILN_TYPE_STRUCT && i < info.field_count; ++i) {
            KilnTypeField candidate{};
            if (types.type_field(type, i, &candidate) != KILN_OK || !candidate.name.ptr ||
                std::string_view(candidate.name.ptr, candidate.name.len) != name) continue;
            if (!type_info(types, candidate.type, member) || candidate.offset > info.type_size ||
                member.type_size > info.type_size - candidate.offset) return false;
            found = candidate;
            return true;
        }
        if (info.kind != KILN_TYPE_STRUCT && info.kind != KILN_TYPE_TYPEDEF) break;
        type = info.inner;
    }
    return false;
}

bool input_offset(const KilnTypesApi& types, const char* root, const char* group, const char* name, size_t& offset,
                  size_t bytes, const KilnType** out_type = nullptr) {
    KilnTypeField outer{}, inner{};
    KilnTypeInfo group_type{}, bits_type{};
    if (!field(types, types.type_by_name(str(root)), group, outer, group_type) ||
        !field(types, outer.type, name, inner, bits_type) || bits_type.type_size != bytes) return false;
    if (out_type) *out_type = inner.type;
    offset = static_cast<size_t>(outer.offset + inner.offset);
    return true;
}

bool enum_value(const KilnTypesApi& types, const KilnType* type, uint32_t count, std::string_view lookup, int64_t& value) {
    for (uint32_t i = 0; i < count; ++i) {
        KilnStr name{};
        if (types.type_enum(type, i, &name, &value) == KILN_OK && name.ptr &&
            std::string_view(name.ptr, name.len) == lookup) return true;
    }
    return false;
}

bool bind_frame_layout(FrameLayout& layout) {
    const KilnType* logical = nullptr;
    const auto* types = service<KilnTypesApi>(KILN_TYPES_SERVICE, KILN_TYPES_VERSION,
                                             offsetof(KilnTypesApi, type_enum) + sizeof(void*));
    if (!types || !types->type_by_name || !types->type_info || !types->type_field || !types->type_enum ||
        !layout_constant("playerHolds/frame.raw_slot", layout.raw_slot) ||
        !layout_constant("playerHolds/frame.consumed_slot", layout.consumed_slot) ||
        !layout_constant("playerHolds/context.job", layout.job) ||
        !layout_constant("playerHolds/job.slice_storage", layout.slice_storage) ||
        !playerstate::input::digital_input_offset(types, layout.digital_input) ||
        !input_offset(*types, "keen::ecs::ServerConsumedPlayerInput", "inputConsumer", "logicalStates",
                      layout.logical_states, sizeof(uint64_t), &logical) || !player_input_mask(*types, logical))
        return false;

    const auto* input = types->type_by_name(str("keen::ecs::PlayerInputType"));
    KilnTypeInfo info{};
    if (!type_info(*types, input, info) || info.kind != KILN_TYPE_ENUM) return false;
    const auto bit = [&](const char* name) -> uint64_t {
        const auto index = player_input_index(*types, input, name);
        return index < 0 ? 0 : uint64_t{1} << index;
    };
    const uint64_t jump = bit("Jump");
    constexpr const char* movement[] = {"Jump", "DiveAscend", "DiveDescend", "Sprint", "Walk", "Sneak"};
    for (const char* name : movement) {
        const uint64_t value = bit(name);
        if (!value || (layout.move & value)) {
            layout.move = 0;
            break;
        }
        layout.move |= value;
    }
    layout.glide = bit("Glider");
    if (layout.glide & layout.move) {
        layout.move = 0;
        layout.glide = 0;
    }
    layout.dodge = bit("Evade");
    if (layout.dodge & (layout.move | layout.glide)) layout.dodge = 0;
    layout.edges = jump | layout.glide | layout.dodge;
    KilnTypeField method{};
    KilnTypeInfo method_type{};
    int64_t none = -1;
    if (layout_constant("playerHolds/frame.cursor_slot", layout.cursor_slot) &&
        input_offset(*types, "keen::ecs::ServerCursor", "currentBuildingItemInstance", "itemId",
                     layout.building_item, sizeof(uint32_t)) &&
        field(*types, types->type_by_name(str("keen::ecs::ServerCursor")), "selectedObjectDismantleMethod", method, method_type) &&
        method_type.kind == KILN_TYPE_ENUM && method_type.type_size == sizeof(uint8_t) &&
        enum_value(*types, method.type, method_type.field_count, "None", none) && none >= 0 && none <= UINT8_MAX) {
        const uint64_t secondary = bit("SecondaryBuildingAction"), undo = bit("BuildingUndo");
        const uint64_t press = bit("MainhandAction"), tap = bit("MainhandAction_Tap");
        const uint64_t hold = bit("MainhandAction_Hold"), release = bit("MainhandAction_Release");
        const uint64_t contextual = bit("ContextualAction"), contextual_tap = bit("ContextualAction_Tap");
        const uint64_t contextual_hold = bit("ContextualAction_Hold");
        if (secondary && undo && press && tap && hold && release && contextual && contextual_tap && contextual_hold) {
            layout.dismantle_method = method.offset;
            layout.no_dismantle = static_cast<uint8_t>(none);
            layout.building = secondary | undo;
            layout.building_primary = press | tap | hold | release;
            layout.building_context = contextual | contextual_tap | contextual_hold;
            layout.edges |= layout.building | layout.building_primary | layout.building_context;
        }
    }
    return true;
}

void refresh_active() {
    g_server_active.store(g_holds.active(), std::memory_order_release);
    g_active.store(g_holds.active() || g_projecting || g_rearming, std::memory_order_release);
}

uint64_t stamp(const KilnPlayer& player) { return entitystamp::player(player.handle, player.joined_step); }

bool current_player(KilnEntity entity, KilnPlayer& player) {
    player.size = sizeof player;
    return entity && entity <= kPlayers && g_players &&
           g_players->get(entity, &player) == KILN_OK && player.state == KILN_PLAYER_IN_GAME &&
           (player.flags & KILN_PLAYER_FROM_RECORDS);
}

struct ProgramPlayer {
    PlayerKey key;
    uint32_t kind;
};
bool program_player(uintptr_t ctx, ProgramPlayer& p) {
    if (!ctx) return false;
    const auto job = *reinterpret_cast<const uintptr_t*>(ctx + g_layout.job);
    // Use the slice's storage as kiln.world does. The Item job's secondary storage slot may be empty here.
    const auto* storage = job ? *reinterpret_cast<const uint8_t* const*>(job + g_layout.slice_storage) : nullptr;
    if (!storage) return false;
    p.kind = storage[g_storage_kind];
    if (p.kind > KILN_WORLD_PREDICTION) return false;

    KilnSessionInfo session{};
    session.size = sizeof session;
    if (g_api->session(&session) != KILN_OK || !session.worlds[p.kind] ||
        reinterpret_cast<uintptr_t>(storage) != session.worlds[p.kind] + g_world_storage)
        return false;
    const auto current = gate::functions::world::currentEntityId::call(g_owner, reinterpret_cast<void*>(ctx), &p.key.entity);
    if (!current.ok() || !current.value || !p.key.entity || p.key.entity > kPlayers) return false;

    if (p.kind != KILN_WORLD_SERVER) {
        KilnClientState client{};
        client.size = sizeof client;
        if (!g_client || g_client->state(&client) != KILN_OK || client.local_player != p.key.entity) return false;
        if (session.state != KILN_SESSION_HOST) {
            if (client.session != KILN_SESSION_REMOTE) return false;
            p.key.world = client.client_session;
            return p.key.world != 0;
        }
    }
    KilnPlayer player{};
    if (!current_player(p.key.entity, player)) return false;
    p.key.world = session.sessions[KILN_WORLD_SERVER];
    p.key.connection = stamp(player);
    return p.key.world != 0;
}

uint32_t mask(const ProgramPlayer& p) {
    return p.key.connection ? g_holds.mask(p.key) : g_projection.mask(p.key.world, p.key.entity, g_client_link);
}

template <class T> T read(uintptr_t p) {
    T value;
    std::memcpy(&value, reinterpret_cast<const void*>(p), sizeof value);
    return value;
}

uint64_t suppressed_inputs(uint32_t actions, uintptr_t cursor) {
    uint64_t result = ((actions & Move) ? g_layout.move : 0) | ((actions & Glide) ? g_layout.glide : 0) |
                      ((actions & Dodge) ? g_layout.dodge : 0);
    if (!(actions & Build)) return result;
    result |= g_layout.building;
    if (!cursor) return result;
    if (read<uint32_t>(cursor + g_layout.building_item)) result |= g_layout.building_primary;
    // The same contextual inputs drive ordinary interactions when the game has no dismantle selection.
    if (read<uint8_t>(cursor + g_layout.dismantle_method) != g_layout.no_dismantle) result |= g_layout.building_context;
    return result;
}

void on_frame(KilnRegisters& r) {
    if (!g_active.load(std::memory_order_acquire)) return;
    ProgramPlayer p{};
    if (!program_player(r.rbx, p)) return;
    const auto raw = read<uintptr_t>(r.rbp + g_layout.raw_slot);
    const auto consumed = read<uintptr_t>(r.rbp + g_layout.consumed_slot);
    if (!raw || !consumed) return;
    const auto held = read<uint64_t>(raw + g_layout.digital_input);
    const auto logical = read<uint64_t>(consumed + g_layout.logical_states);

    uint64_t filtered;
    {
        std::lock_guard lock(g_mutex);
        auto& keys = g_keys[p.kind][p.key.entity - 1];
        const bool was_latched = !keys.input.empty();
        if (keys.player != p.key) keys = {p.key, {}};
        const auto actions = mask(p);
        const auto cursor = (actions & Build) ? read<uintptr_t>(r.rbp + g_layout.cursor_slot) : 0;
        const auto suppressed = suppressed_inputs(actions, cursor);
        const auto passed = keys.input.filter(held, suppressed, g_layout.edges, {g_layout.building_primary, g_layout.building_context});
        const bool latched = !keys.input.empty();
        if (was_latched != latched) {
            if (latched) ++g_rearming;
            else --g_rearming;
            refresh_active();
        }
        filtered = logical & ~(suppressed | (held & ~passed));
    }
    if (filtered != logical) std::memcpy(reinterpret_cast<void*>(consumed + g_layout.logical_states), &filtered, sizeof filtered);
}

void on_movement(KilnRegisters& r) {
    if (!g_active.load(std::memory_order_acquire)) return;
    ProgramPlayer p{};
    if (!program_player(r.r13, p)) return;
    std::lock_guard lock(g_mutex);
    if (!(mask(p) & Move)) return;
    r.xmm0 = {};
    r.xmm2 = {};
}

void on_glider(KilnRegisters& r) {
    if (!g_active.load(std::memory_order_acquire)) return;
    ProgramPlayer p{};
    if (!program_player(r.rbx, p)) return;
    std::lock_guard lock(g_mutex);
    if (mask(p) & Glide) r.rcx &= ~uintptr_t{0xff};
}

void on_building(KilnRegisters& r, uintptr_t context, BuildingProgram program) {
    if (!(g_installed & Build) || !g_active.load(std::memory_order_acquire)) return;
    ProgramPlayer p{};
    if (!program_player(context, p)) return;
    std::lock_guard lock(g_mutex);
    // A stock sequence may already be running when the handle arrives. Advance the game's row iterator
    // before that sequence can edit the world or inventory.
    if (mask(p) & Build) r.rip = g_building_next[program];
}

void on_blueprint(KilnRegisters& r) { on_building(r, r.r15, Blueprint); }
void on_prop(KilnRegisters& r) { on_building(r, r.r15, Prop); }
void on_dismantle(KilnRegisters& r) { on_building(r, r.r13, Dismantle); }
void on_undo(KilnRegisters& r) { on_building(r, r.rsi, Undo); }

void clear_keys(uint32_t kind, KilnEntity entity = 0, uint64_t connection = 0) {
    const auto clear = [connection](Keys& keys) {
        if (connection && keys.player.connection != connection) return;
        if (!keys.input.empty()) --g_rearming;
        keys = {};
    };
    if (entity) clear(g_keys[kind][entity - 1]);
    else for (auto& keys : g_keys[kind]) clear(keys);
}

void clear_client_keys() {
    clear_keys(KILN_WORLD_CLIENT);
    clear_keys(KILN_WORLD_PREDICTION);
}

void KILN_CALL on_world(const KilnWorldEvent* event, void*) {
    std::lock_guard lock(g_mutex);
    if (event->kind == KILN_WORLD_SERVER) {
        g_holds.clear();
        g_confirmed = {};
        clear_keys(KILN_WORLD_SERVER);
        clear_client_keys();
    } else if (event->kind == KILN_WORLD_CLIENT) {
        g_projection.clear();
        g_projecting = false;
        g_client_link = 0;
        clear_client_keys();
    } else if (event->kind == KILN_WORLD_PREDICTION) {
        clear_keys(KILN_WORLD_PREDICTION);
    }
    refresh_active();
}

void KILN_CALL on_player(const KilnPlayerEvent* event, void*) {
    const auto& player = event->player;
    if (event->kind != KILN_PLAYER_LEFT || !player.entity || player.entity > kPlayers) return;
    std::lock_guard lock(g_mutex);
    const auto connection = stamp(player);
    g_holds.remove_if([&](PlayerKey key) { return key.entity == player.entity && key.connection == connection; });
    auto& confirmation = g_confirmed[player.entity - 1];
    if (confirmation.player.connection == connection) confirmation = {};
    for (uint32_t kind = 0; kind < KILN_WORLD_KINDS; ++kind) clear_keys(kind, player.entity, connection);
    refresh_active();
}

void KILN_CALL on_owner_retiring(KilnOwner owner, void*) {
    std::lock_guard lock(g_mutex);
    if (owner == g_bridge.load(std::memory_order_relaxed)) {
        g_peer_mask.store(nullptr, std::memory_order_release);
        g_bridge.store(0, std::memory_order_release);
        g_projection.clear();
        g_projecting = false;
        g_client_link = 0;
        g_holds.clear_remote();
        g_confirmed = {};
        clear_client_keys();
    }
    g_holds.retire(owner);
    refresh_active();
}

bool lab_bot(const KilnPlayer& player) {
    const auto* lab = service<KilnLabBotApi>(KILN_LABBOT_SERVICE, KILN_LABBOT_VERSION,
                                           offsetof(KilnLabBotApi, list) + sizeof(void*));
    if (!lab || !lab->list) return false;
    std::array<KilnLabBotInfo, kPlayers> bots{};
    for (auto& bot : bots) bot.size = sizeof bot;
    uint32_t count = 0;
    if (lab->list(bots.data(), static_cast<uint32_t>(bots.size()), &count) != KILN_OK) return false;
    for (uint32_t i = 0; i < count && i < bots.size(); ++i)
        if (bots[i].phase == KILN_LABBOT_IN_GAME && bots[i].entity == player.entity && bots[i].player == player.handle)
            return true;
    return false;
}

bool player_machine(const KilnPlayer& player, uint32_t& machine) {
    KilnPlayerSlotRaw slot{};
    slot.size = sizeof slot;
    if (!g_players->raw_slot || g_players->raw_slot(player.slot, &slot) != KILN_OK ||
        slot.state != 3 || slot.entity != player.entity || slot.handle != player.handle || slot.account_id != player.account_id)
        return false;
    machine = slot.peer;
    return true;
}

// The roster is a Pre snapshot. Check the live slot even for a host or bot that has no remote projection.
bool server_key(KilnEntity entity, uint64_t requested_stamp, PlayerKey& key, KilnPlayer& player, uint32_t& machine) {
    KilnSessionInfo session{};
    session.size = sizeof session;
    if (g_api->session(&session) != KILN_OK || !session.worlds[KILN_WORLD_SERVER] || !current_player(entity, player) ||
        stamp(player) != requested_stamp || !player_machine(player, machine))
        return false;
    key = {session.sessions[KILN_WORLD_SERVER], entity, requested_stamp};
    return key.world != 0;
}

uint32_t projected_peer_mask(KilnEntity entity, uint32_t machine) {
    const auto peer_mask = g_peer_mask.load(std::memory_order_acquire);
    return peer_mask ? peer_mask(entity, machine) : 0;
}

bool in_server_tick() {
    return g_api->on_world_thread(KILN_WORLD_SERVER) && g_world && g_world->in_program && !g_world->in_program();
}

KilnResult player_availability(KilnEntity entity, uint64_t requested_stamp, uint32_t actions,
                               PlayerKey& key, uint32_t& available, const char*& reason, bool& remote) {
    if (!in_server_tick())
        return KILN_ERR_WRONG_THREAD;
    if (!g_installed) { reason = g_setup_reason; return KILN_OK; }

    KilnPlayer player{};
    uint32_t machine = 0;
    if (!server_key(entity, requested_stamp, key, player, machine)) return KILN_ERR_NOT_FOUND;

    KilnClientState client{};
    client.size = sizeof client;
    const bool local_host = g_client && g_client->state(&client) == KILN_OK &&
        client.session == KILN_SESSION_HOST && client.local_player == entity;
    remote = !local_host && !lab_bot(player);
    const auto peer = remote ? projected_peer_mask(entity, machine) : g_installed;
    available = g_installed & peer & actions;
    if ((actions & Build) && !(g_installed & Build)) reason = "building hold requires qualified placement, removal, and undo gates";
    else if ((actions & Dodge) && !(g_installed & Dodge)) reason = "dodge hold has no qualified pre-cost gate";
    else if (actions & ~g_installed) reason = "a required game action gate is unavailable on this build";
    else if (actions & ~peer) reason = "the player's connection lacks a ready projection for the requested actions";
    return KILN_OK;
}

KilnResult KILN_CALL status(KilnEntity entity, uint64_t player_stamp, uint32_t actions, KilnPlayerHoldStatus* out) {
    if (!entity || !player_stamp || !actions || (actions & ~All) || !out || out->size < sizeof *out)
        return KILN_ERR_INVALID_ARGUMENT;
    KilnPlayerHoldStatus result{};
    result.size = sizeof result;
    PlayerKey key{};
    const char* reason = "";
    bool remote = false;
    const auto rc = player_availability(entity, player_stamp, actions, key, result.available, reason, remote);
    if (rc != KILN_OK) return rc;
    std::lock_guard lock(g_mutex);
    result.held = g_holds.mask(key);
    std::snprintf(result.reason, sizeof result.reason, "%s", reason);
    *out = result;
    return KILN_OK;
}

KilnResult KILN_CALL acquire(KilnOwner owner, KilnEntity entity, uint64_t player_stamp, uint32_t actions, KilnHandle* out) {
    if (out) *out = 0;
    if (!owner || !entity || !player_stamp || !actions || (actions & ~All) || !out)
        return KILN_ERR_INVALID_ARGUMENT;
    PlayerKey key{};
    uint32_t available = 0;
    const char* reason = "";
    bool remote = false;
    const auto rc = player_availability(entity, player_stamp, actions, key, available, reason, remote);
    if (rc != KILN_OK) return rc;
    if (available != actions) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lock(g_mutex);
    uint32_t grants = 0;
    if (g_owners->grants(owner, &grants) != KILN_OK) return KILN_ERR_REVOKED;
    if (remote && !g_bridge.load(std::memory_order_acquire)) return KILN_ERR_UNAVAILABLE;
    *out = g_holds.acquire(owner, key, actions, available, remote);
    refresh_active();
    return *out ? KILN_OK : KILN_ERR_BUFFER_TOO_SMALL;
}

KilnResult KILN_CALL release(KilnOwner owner, KilnHandle hold) {
    std::lock_guard lock(g_mutex);
    if (!g_holds.release(owner, hold)) return KILN_ERR_INVALID_ARGUMENT;
    refresh_active();
    return KILN_OK;
}

KilnResult KILN_CALL is_installed(KilnOwner owner, KilnHandle handle, uint32_t* out) {
    if (!owner || !handle || !out) return KILN_ERR_INVALID_ARGUMENT;
    *out = 0;
    if (!in_server_tick()) return KILN_ERR_WRONG_THREAD;
    Holds::Hold hold{};
    {
        std::lock_guard lock(g_mutex);
        const auto* live = g_holds.find(owner, handle);
        if (!live) return KILN_OK;
        hold = *live;
    }
    PlayerKey key{};
    KilnPlayer player{};
    uint32_t machine = 0;
    if (!server_key(hold.player.entity, hold.player.connection, key, player, machine) || key != hold.player) return KILN_OK;
    if (hold.remote && (projected_peer_mask(player.entity, machine) & hold.actions) != hold.actions)
        return KILN_OK;
    std::lock_guard lock(g_mutex);
    *out = g_holds.find(owner, handle) && (!hold.remote || g_confirmed[key.entity - 1].covers(hold, machine));
    return KILN_OK;
}

const KilnPlayerActionHoldsApi kTable{
    {sizeof(KilnPlayerActionHoldsApi), KILN_PLAYER_ACTION_HOLDS_VERSION}, &status, &acquire, &release, &is_installed
};

uint32_t KILN_CALL installed() { return g_installed; }

bool linked(KilnOwner owner) { return owner && g_bridge.load(std::memory_order_acquire) == owner; }

KilnResult KILN_CALL attach(KilnOwner owner, KilnPlayerHoldsPeer peer) {
    if (!owner || !peer) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_installed) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lock(g_mutex);
    uint32_t grants = 0;
    if (g_owners->grants(owner, &grants) != KILN_OK) return KILN_ERR_REVOKED;
    if (g_bridge.load(std::memory_order_acquire)) return KILN_ERR_UNAVAILABLE;
    g_bridge.store(owner, std::memory_order_release);
    g_peer_mask.store(peer, std::memory_order_release);
    return KILN_OK;
}

uint32_t KILN_CALL server_active(KilnOwner owner) {
    return linked(owner) && g_server_active.load(std::memory_order_acquire);
}

uint32_t KILN_CALL server_state(KilnOwner owner, KilnEntity entity, uint64_t stamp, uint32_t machine,
                                uint64_t* world, uint64_t* newest) {
    if (!world || !newest) return 0;
    *world = *newest = 0;
    if (!linked(owner) || !in_server_tick()) return 0;
    PlayerKey key{};
    KilnPlayer player{};
    uint32_t current_machine = 0;
    if (!server_key(entity, stamp, key, player, current_machine) || current_machine != machine)
        return 0;
    std::lock_guard lock(g_mutex);
    const auto snapshot = g_holds.snapshot(key);
    *world = key.world;
    *newest = snapshot.newest;
    return snapshot.actions;
}

KilnResult KILN_CALL server_confirm(KilnOwner owner, KilnEntity entity, uint64_t stamp, uint32_t machine,
                                    uint64_t world, uint64_t newest, uint32_t actions) {
    if (!linked(owner)) return KILN_ERR_REVOKED;
    if (!in_server_tick()) return KILN_ERR_WRONG_THREAD;
    if (!world || (actions && (!newest || (actions & ~g_installed)))) return KILN_ERR_INVALID_ARGUMENT;
    PlayerKey key{};
    KilnPlayer player{};
    uint32_t current_machine = 0;
    if (!server_key(entity, stamp, key, player, current_machine) || key.world != world || current_machine != machine)
        return KILN_ERR_NOT_FOUND;
    std::lock_guard lock(g_mutex);
    g_confirmed[entity - 1] = {key, newest, machine, actions};
    return KILN_OK;
}

void KILN_CALL server_peer_ended(KilnOwner owner, KilnEntity entity, uint64_t disconnected) {
    if (!linked(owner) || !entity || entity > kPlayers || !disconnected) return;
    std::lock_guard lock(g_mutex);
    g_holds.remove_remote(entity, disconnected);
    auto& confirmation = g_confirmed[entity - 1];
    if (confirmation.player.connection == disconnected) confirmation = {};
    refresh_active();
}

uint64_t client_session_for(KilnEntity entity) {
    KilnClientState client{};
    client.size = sizeof client;
    return g_client && g_client->state(&client) == KILN_OK && client.session == KILN_SESSION_REMOTE &&
           entity && client.local_player == entity ? client.client_session : 0;
}

KilnResult KILN_CALL client_replace(KilnOwner owner, uint64_t link, uint64_t revision, KilnEntity entity, uint32_t actions,
                                    uint64_t* out) {
    if (!linked(owner)) return KILN_ERR_REVOKED;
    if (!out || !link || !revision || !entity || (actions & ~g_installed)) return KILN_ERR_INVALID_ARGUMENT;
    *out = 0;
    const auto session = client_session_for(entity);
    if (!session) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lock(g_mutex);
    const auto previous_player = g_projection.entity();
    if (!g_projection.update(session, entity, link, revision, actions, g_installed) &&
        !g_projection.matches(session, entity, link, revision, actions))
        return KILN_ERR_NOT_FOUND;
    if (link != g_client_link || previous_player != entity) clear_client_keys();
    g_client_link = link;
    g_projecting = actions != 0;
    refresh_active();
    *out = session;
    return KILN_OK;
}

uint32_t KILN_CALL client_installed(KilnOwner owner, uint64_t link, uint64_t revision, KilnEntity entity, uint32_t actions,
                                    uint64_t session) {
    if (!linked(owner) || !session || client_session_for(entity) != session) return 0;
    std::lock_guard lock(g_mutex);
    return g_projection.matches(session, entity, link, revision, actions);
}

void KILN_CALL client_clear(KilnOwner owner, uint64_t link) {
    if (!linked(owner)) return;
    std::lock_guard lock(g_mutex);
    if (g_client_link != link) return;
    g_projection.clear();
    g_projecting = false;
    g_client_link = 0;
    clear_client_keys();
    refresh_active();
}

const KilnPlayerHoldsLink kLink{
    {sizeof(KilnPlayerHoldsLink), 2}, &installed, &attach, &server_active, &server_state, &server_confirm, &server_peer_ended,
    &client_replace, &client_installed, &client_clear
};

bool hook(MidHook2& h, const char* name, void (*fn)(KilnRegisters&)) {
    uintptr_t site = 0;
    return g_api->symbol(str(name), &site) == KILN_OK && site && h.install(g_api, g_owner, site, fn, name);
}

bool install_building() {
    if (!g_layout.building || !g_layout.building_primary || !g_layout.building_context || !g_api->feature(str("players.action_hold_building")))
        return false;
    struct Site {
        const char* name;
        const char* next;
        void (*callback)(KilnRegisters&);
    };
    const Site sites[BuildingPrograms]{
        {"playerHolds/BuildBlueprint", "playerHolds/BuildBlueprintNext", &on_blueprint},
        {"playerHolds/BuildProp", "playerHolds/BuildPropNext", &on_prop},
        {"playerHolds/BuildDismantle", "playerHolds/BuildDismantleNext", &on_dismantle},
        {"playerHolds/BuildUndo", "playerHolds/BuildUndoNext", &on_undo},
    };
    for (size_t i = 0; i < std::size(sites); ++i) {
        const auto& s = sites[i];
        uintptr_t entry = 0;
        if (g_api->symbol(str(s.name), &entry) != KILN_OK || !entry ||
            g_api->symbol(str(s.next), &g_building_next[i]) != KILN_OK || !g_building_next[i] ||
            !g_building[i].install_checked(g_api, g_owner, entry, s.callback, s.name)) {
            for (auto& installed : g_building) installed.revoke();
            return false;
        }
    }
    return true;
}

void install() {
    KilnBuildInfo build{};
    build.size = sizeof build;
    if (g_api->build_info(&build) != KILN_OK || !build.verified ||
        !g_api->feature(str("qualified/players.action_hold_input"))) {
        g_setup_reason = "action hold gates require a qualified verified game build";
        return;
    }
    if (!g_api->feature(str("world.lifecycle")) ||
        !gate::functions::world::currentEntityId::is_resolved() ||
        g_api->constant(str("storage.kind"), &g_storage_kind) != KILN_OK || g_storage_kind < 0 ||
        g_api->constant(str("world.storage"), &g_world_storage) != KILN_OK || g_world_storage < 0) {
        g_setup_reason = "the game's action input gate or world lifecycle is unavailable";
        return;
    }
    if (!bind_frame_layout(g_layout)) {
        g_setup_reason = "player input and its logical consumer could not be resolved by name";
        return;
    }
    g_owners = service<KilnOwnersInternalApi>(KILN_OWNERS_INTERNAL_SERVICE, 1, offsetof(KilnOwnersInternalApi, owner_id));
    const auto* hooks = hooks_v2(g_api);
    KilnHandle handle = 0;
    if (!g_players || !g_players->get || !g_players->raw_slot || !g_players->subscribe || !g_world || !g_world->in_program ||
        !g_owners || !g_owners->grants ||
        !hooks || hooks->header.size < offsetof(KilnHooksApi, subscribe_owner_retiring) + sizeof(void*) ||
        !hooks->subscribe_owner_retiring || hooks->subscribe_owner_retiring(g_owner, &on_owner_retiring, nullptr, &handle) != KILN_OK ||
        g_players->subscribe(g_owner, &on_player, nullptr, &handle) != KILN_OK ||
        g_api->subscribe_world(g_owner, &on_world, nullptr, &handle) != KILN_OK) {
        g_setup_reason = "action holds require owner, player, and world cleanup";
        return;
    }
    if (!hook(g_frame, "playerHolds/Frame", &on_frame)) {
        g_setup_reason = "the action input gate could not be installed";
        return;
    }
    if (g_layout.move && g_api->feature(str("players.action_hold_movement")) && hook(g_movement, "playerHolds/Movement", &on_movement))
        g_installed |= Move;
    if (g_layout.glide && g_api->feature(str("players.action_hold_glider")) && hook(g_glider, "playerHolds/GliderHint", &on_glider))
        g_installed |= Glide;
    if (g_layout.dodge && g_api->feature(str("players.action_hold_dodge"))) g_installed |= Dodge;
    if (install_building()) g_installed |= Build;
    if (!g_installed) g_setup_reason = "the movement, glider, dodge and building gates are unavailable";
}

} // namespace

void ready(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
    g_players = service<KilnPlayersApi>(KILN_PLAYERS_SERVICE, KILN_PLAYERS_VERSION,
                                       offsetof(KilnPlayersApi, raw_slot) + sizeof(void*));
    g_world = service<KilnWorldApi>(KILN_WORLD_SERVICE, 4, offsetof(KilnWorldApi, in_program) + sizeof(void*));
    g_client = service<KilnClientApi>(KILN_CLIENT_SERVICE, KILN_CLIENT_VERSION, offsetof(KilnClientApi, state) + sizeof(void*));
    if (g_client && !g_client->state) g_client = nullptr;
    install();
    api->register_service(owner, str(KILN_PLAYER_ACTION_HOLDS_SERVICE), &kTable);
    api->register_service(owner, str(KILN_PLAYER_HOLDS_LINK), &kLink);
}
}
