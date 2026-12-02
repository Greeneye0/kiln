// SPDX-License-Identifier: MIT
#include <windows.h>

#include <atomic>
#include <cstdio>
#include <cstring>
#include <mutex>

#include "../../core/src/entity_stamp.h"
#include "../../core/src/owners_internal.h"
#include "action_holds.h"
#include "action_holds_link.h"
#include "action_holds_state.h"
#include "kiln_hook.hpp"
#include "services/kiln_client.h"
#include "services/kiln_labbot.h"
#include "services/kiln_player_action_holds.h"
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
using CurrentEntityFn = uint32_t* (*)(void*, uint32_t*);
using JobStorageFn = void* (*)(void*);
CurrentEntityFn g_current_entity = nullptr;
JobStorageFn g_job_storage = nullptr;
int64_t g_storage_kind = -1, g_world_storage = -1;
uint32_t g_installed = 0;
const char* g_setup_reason = "player hold gates are not initialized";
MidHook2 g_frame, g_movement, g_glider;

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
struct Keys {
    PlayerKey player;
    InputRearm input;
};
std::array<std::array<Keys, kPlayers>, KILN_WORLD_KINDS> g_keys;
uint32_t g_rearming = 0;

// Static ABI checks for these layouts are in action_holds_sigdb_test.py for each accepted executable.
constexpr uintptr_t kConsumedSlot = 0x1f;  // begin_frame's iterator: ServerConsumedPlayerInput
constexpr uintptr_t kRawSlot = 7;         // begin_frame's iterator: PlayerInput
constexpr size_t kLogicalStates = 8;      // ServerConsumedPlayerInput.inputConsumer.logicalStates
constexpr size_t kDigitalInput = 0x3b8;   // PlayerInput.fromClient.digitalInput
constexpr uint64_t bit(unsigned index) { return uint64_t{1} << index; }
constexpr uint64_t kMovementInputs = bit(32) | bit(35) | bit(36) | bit(54) | bit(55) | bit(56);
constexpr uint64_t kGliderInput = bit(37);
constexpr uint64_t kEdgeInputs = bit(32) | kGliderInput;

KilnStr str(const char* s) { return {s, std::strlen(s)}; }

template <class T> const T* service(const char* name, uint32_t version, size_t need) {
    const auto* table = static_cast<const T*>(g_api->service(str(name), version));
    return table && table->header.size >= need ? table : nullptr;
}

template <class F> bool resolve(const char* name, F& fn) {
    uintptr_t a = 0;
    if (g_api->symbol(str(name), &a) != KILN_OK || !a) return false;
    fn = reinterpret_cast<F>(a);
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
    auto* job = *reinterpret_cast<void**>(ctx);
    auto* storage = job ? static_cast<const uint8_t*>(g_job_storage(job)) : nullptr;
    if (!storage) return false;
    p.kind = storage[g_storage_kind];
    if (p.kind > KILN_WORLD_PREDICTION) return false;

    KilnSessionInfo session{};
    session.size = sizeof session;
    if (g_api->session(&session) != KILN_OK || !session.worlds[p.kind] ||
        reinterpret_cast<uintptr_t>(storage) != session.worlds[p.kind] + g_world_storage)
        return false;
    g_current_entity(reinterpret_cast<void*>(ctx), &p.key.entity);
    if (!p.key.entity || p.key.entity > kPlayers) return false;

    if (p.kind == KILN_WORLD_SERVER || session.state == KILN_SESSION_HOST) {
        KilnPlayer player{};
        if (!current_player(p.key.entity, player)) return false;
        if (p.kind == KILN_WORLD_PREDICTION) {
            KilnClientState client{};
            client.size = sizeof client;
            if (!g_client || g_client->state(&client) != KILN_OK || client.local_player != p.key.entity)
                return false;
        }
        p.key.world = session.sessions[KILN_WORLD_SERVER];
        p.key.connection = stamp(player);
    } else {
        KilnClientState client{};
        client.size = sizeof client;
        if (!g_client || g_client->state(&client) != KILN_OK || client.session != KILN_SESSION_REMOTE ||
            client.local_player != p.key.entity)
            return false;
        p.key.world = client.client_session;
    }
    return p.key.world != 0;
}

uint32_t mask(const ProgramPlayer& p) {
    return p.key.connection ? g_holds.mask(p.key) : g_projection.mask(p.key.world, p.key.entity, g_client_link);
}

uint64_t suppressed_inputs(uint32_t actions) {
    return ((actions & Move) ? kMovementInputs : 0) | ((actions & Glide) ? kGliderInput : 0);
}

template <class T> T read(uintptr_t p) {
    T value;
    std::memcpy(&value, reinterpret_cast<const void*>(p), sizeof value);
    return value;
}

void on_frame(KilnRegisters& r) {
    if (!g_active.load(std::memory_order_acquire)) return;
    ProgramPlayer p{};
    if (!program_player(r.rbx, p)) return;
    const auto raw = read<uintptr_t>(r.rbp + kRawSlot);
    const auto consumed = read<uintptr_t>(r.rbp + kConsumedSlot);
    if (!raw || !consumed) return;
    const auto held = read<uint64_t>(raw + kDigitalInput);
    const auto logical = read<uint64_t>(consumed + kLogicalStates);

    uint64_t filtered;
    {
        std::lock_guard lock(g_mutex);
        auto& keys = g_keys[p.kind][p.key.entity - 1];
        const bool was_latched = !keys.input.empty();
        if (keys.player != p.key) keys = {p.key, {}};
        const auto suppressed = suppressed_inputs(mask(p));
        const auto passed = keys.input.filter(held, suppressed, kEdgeInputs);
        const bool latched = !keys.input.empty();
        if (was_latched != latched) {
            if (latched) ++g_rearming;
            else --g_rearming;
            refresh_active();
        }
        filtered = logical & ~(suppressed | (held & ~passed));
    }
    if (filtered != logical) std::memcpy(reinterpret_cast<void*>(consumed + kLogicalStates), &filtered, sizeof filtered);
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

void clear_keys(uint32_t kind, KilnEntity entity = 0) {
    const auto clear = [](Keys& keys) {
        if (!keys.input.empty()) --g_rearming;
        keys = {};
    };
    if (entity) clear(g_keys[kind][entity - 1]);
    else for (auto& keys : g_keys[kind]) clear(keys);
}

void KILN_CALL on_world(const KilnWorldEvent* event, void*) {
    std::lock_guard lock(g_mutex);
    if (event->kind == KILN_WORLD_SERVER) {
        g_holds.clear();
        clear_keys(KILN_WORLD_SERVER);
        clear_keys(KILN_WORLD_PREDICTION);
    } else if (event->kind == KILN_WORLD_CLIENT) {
        g_projection.clear();
        g_projecting = false;
        g_client_link = 0;
        clear_keys(KILN_WORLD_PREDICTION);
    }
    refresh_active();
}

void KILN_CALL on_player(const KilnPlayerEvent* event, void*) {
    const auto& player = event->player;
    if (event->kind != KILN_PLAYER_LEFT || !player.entity || player.entity > kPlayers) return;
    std::lock_guard lock(g_mutex);
    g_holds.remove_if([&](PlayerKey key) { return key.entity == player.entity && key.connection == stamp(player); });
    clear_keys(KILN_WORLD_SERVER, player.entity);
    clear_keys(KILN_WORLD_PREDICTION, player.entity);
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
        clear_keys(KILN_WORLD_PREDICTION);
    }
    g_holds.retire(owner);
    refresh_active();
}

bool lab_bot(const KilnPlayer& player) {
    const auto* lab = service<KilnLabBotApi>(KILN_LABBOT_SERVICE, KILN_LABBOT_VERSION,
                                           offsetof(KilnLabBotApi, list) + sizeof(void*));
    if (!lab || !lab->list) return false;
    std::array<KilnLabBotInfo, kPlayers> bots{};
    uint32_t count = 0;
    if (lab->list(bots.data(), static_cast<uint32_t>(bots.size()), &count) != KILN_OK) return false;
    for (uint32_t i = 0; i < count && i < bots.size(); ++i)
        if (bots[i].phase == KILN_LABBOT_IN_GAME && bots[i].entity == player.entity && bots[i].player == player.handle)
            return true;
    return false;
}

bool server_key(KilnEntity entity, uint64_t requested_stamp, PlayerKey& key, KilnPlayer& player) {
    KilnSessionInfo session{};
    session.size = sizeof session;
    if (g_api->session(&session) != KILN_OK || !session.worlds[KILN_WORLD_SERVER] || !current_player(entity, player) ||
        stamp(player) != requested_stamp)
        return false;
    key = {session.sessions[KILN_WORLD_SERVER], entity, requested_stamp};
    return key.world != 0;
}

bool player_machine(const KilnPlayer& player, uint32_t& machine) {
    KilnPlayerSlotRaw slot{};
    slot.size = sizeof slot;
    if (!g_players->raw_slot || g_players->raw_slot(player.slot, &slot) != KILN_OK ||
        slot.state != 3 || slot.entity != player.entity || slot.handle != player.handle)
        return false;
    machine = slot.peer;
    return true;
}

uint32_t projected_peer_mask(const KilnPlayer& player) {
    const auto peer_mask = g_peer_mask.load(std::memory_order_acquire);
    uint32_t machine = 0;
    return peer_mask && player_machine(player, machine) ? peer_mask(player.entity, machine, stamp(player)) : 0;
}

KilnResult player_availability(KilnEntity entity, uint64_t requested_stamp, uint32_t actions,
                               PlayerKey& key, uint32_t& available, const char*& reason, bool& remote) {
    if (!g_api->on_world_thread(KILN_WORLD_SERVER) || (g_world && g_world->in_program && g_world->in_program()))
        return KILN_ERR_WRONG_THREAD;
    if (!g_installed) { reason = g_setup_reason; return KILN_OK; }

    KilnPlayer player{};
    if (!server_key(entity, requested_stamp, key, player)) return KILN_ERR_NOT_FOUND;

    KilnClientState client{};
    client.size = sizeof client;
    const bool local_host = g_client && g_client->state(&client) == KILN_OK &&
        client.session == KILN_SESSION_HOST && client.local_player == entity;
    remote = !local_host && !lab_bot(player);
    const auto peer = remote ? projected_peer_mask(player) : g_installed;
    available = g_installed & peer & actions;
    if (actions & Build) reason = "building hold requires qualified placement, removal, and undo gates";
    else if (actions & Dodge) reason = "dodge hold has no qualified pre-cost gate";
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

const KilnPlayerActionHoldsApi kTable{
    {sizeof(KilnPlayerActionHoldsApi), KILN_PLAYER_ACTION_HOLDS_VERSION}, &status, &acquire, &release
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

uint32_t KILN_CALL server_mask(KilnOwner owner, KilnEntity entity, uint64_t requested_stamp, uint32_t machine) {
    if (!linked(owner) || !g_api->on_world_thread(KILN_WORLD_SERVER)) return 0;
    PlayerKey key{};
    KilnPlayer player{};
    uint32_t current_machine = 0;
    if (!server_key(entity, requested_stamp, key, player) || !player_machine(player, current_machine) ||
        current_machine != machine)
        return 0;
    std::lock_guard lock(g_mutex);
    return g_holds.mask(key);
}

void KILN_CALL server_peer_ended(KilnOwner owner, KilnEntity entity, uint64_t disconnected) {
    if (!linked(owner) || !entity || !disconnected) return;
    std::lock_guard lock(g_mutex);
    g_holds.remove_remote(entity, disconnected);
    refresh_active();
}

KilnResult KILN_CALL client_replace(KilnOwner owner, uint64_t link, uint64_t revision, KilnEntity entity, uint32_t actions) {
    if (!linked(owner)) return KILN_ERR_REVOKED;
    if (!link || !revision || !entity || (actions & ~g_installed)) return KILN_ERR_INVALID_ARGUMENT;
    KilnClientState client{};
    client.size = sizeof client;
    if (!g_client || g_client->state(&client) != KILN_OK || !client.local_player || client.session != KILN_SESSION_REMOTE)
        return KILN_ERR_UNAVAILABLE;
    if (client.local_player != entity) return KILN_ERR_NOT_FOUND;
    std::lock_guard lock(g_mutex);
    if (!g_projection.update(client.client_session, entity, link, revision, actions, g_installed))
        return KILN_ERR_NOT_FOUND;
    g_client_link = link;
    g_projecting = actions != 0;
    refresh_active();
    return KILN_OK;
}

void KILN_CALL client_clear(KilnOwner owner, uint64_t link) {
    if (!linked(owner)) return;
    std::lock_guard lock(g_mutex);
    if (g_client_link != link) return;
    g_projection.clear();
    g_projecting = false;
    g_client_link = 0;
    clear_keys(KILN_WORLD_PREDICTION);
    refresh_active();
}

const KilnPlayerHoldsLink kLink{
    {sizeof(KilnPlayerHoldsLink), 1}, &installed, &attach, &server_active, &server_mask, &server_peer_ended,
    &client_replace, &client_clear
};

bool hook(MidHook2& h, const char* name, void (*fn)(KilnRegisters&)) {
    uintptr_t site = 0;
    return g_api->symbol(str(name), &site) == KILN_OK && site && h.install(g_api, g_owner, site, fn, name);
}

void install() {
    // The static input enum and iterator proofs apply to these exact executable hashes only.
    KilnBuildInfo build{};
    build.size = sizeof build;
    constexpr const char* kServer = "d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605";
    constexpr const char* kClient = "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d";
    if (g_api->build_info(&build) != KILN_OK || !build.verified ||
        std::strcmp(build.exe_sha256, build.side == KILN_SIDE_SERVER ? kServer : kClient) != 0) {
        g_setup_reason = "action hold gates require a qualified verified game build";
        return;
    }
    if (!g_api->feature(str("players.action_hold_input")) || !g_api->feature(str("world.lifecycle")) ||
        !resolve("world/CurrentEntityId", g_current_entity) || !resolve("items/JobStorage", g_job_storage) ||
        g_api->constant(str("storage.kind"), &g_storage_kind) != KILN_OK || g_storage_kind < 0 ||
        g_api->constant(str("world.storage"), &g_world_storage) != KILN_OK || g_world_storage < 0) {
        g_setup_reason = "the game's action input gate or world lifecycle is unavailable";
        return;
    }
    g_owners = service<KilnOwnersInternalApi>(KILN_OWNERS_INTERNAL_SERVICE, 1, offsetof(KilnOwnersInternalApi, owner_id));
    const auto* hooks = hooks_v2(g_api);
    KilnHandle handle = 0;
    if (!g_players || !g_players->subscribe || !g_owners || !g_owners->grants ||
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
    if (g_api->feature(str("players.action_hold_movement")) && hook(g_movement, "playerHolds/Movement", &on_movement))
        g_installed |= Move;
    if (g_api->feature(str("players.action_hold_glider")) && hook(g_glider, "playerHolds/GliderHint", &on_glider))
        g_installed |= Glide;
    if (!g_installed) g_setup_reason = "the movement and glider gates are unavailable";
}

} // namespace

void ready(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
    g_players = service<KilnPlayersApi>(KILN_PLAYERS_SERVICE, KILN_PLAYERS_VERSION,
                                       offsetof(KilnPlayersApi, raw_slot) + sizeof(void*));
    g_world = service<KilnWorldApi>(KILN_WORLD_SERVICE, 4, offsetof(KilnWorldApi, in_program) + sizeof(void*));
    g_client = service<KilnClientApi>(KILN_CLIENT_SERVICE, KILN_CLIENT_VERSION, offsetof(KilnClientApi, state) + sizeof(void*));
    install();
    api->register_service(owner, str(KILN_PLAYER_ACTION_HOLDS_SERVICE), &kTable);
    api->register_service(owner, str(KILN_PLAYER_HOLDS_LINK), &kLink);
}
}
