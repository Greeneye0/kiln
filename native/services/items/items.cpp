// SPDX-License-Identifier: MIT
// gate: binder itemState inventoryState (kiln.items: give / take / move / fuel and the reads; its members are front-ends that tell the Gate)
// gate: raw-function (non-function branch target anchor: items/SortTakeNext)
// kiln.items: give / take items through the game's inventory transaction, read inventories, the item catalog.
//
// The transaction needs a ProgramContext and other-entity accessors, so the service runs it inside its own ECS system
// program "kiln_items" (other-write Inventory, InventorySetup, ...; the same access the game's inventory_actions and
// EMF's emf_inventory declare). The program is registered through kiln.world when that service exists (it owns the
// game's program registration); without it the service registers the program itself (a hook on RegisterAllPrograms).
// Requests queue on any thread, run in the next sim step inside the program, and their callbacks run on the tick
// thread in the following Pre. See native/core/abi/services/kiln_items.h and docs/re/items.md.
#include <atomic>
#include <cstdint>

namespace kitems::detail {

// Fast packed single-atomic flags mirroring the service's mutex-guarded request/result queues so idle Pre ticks and
// idle kiln_items program updates exit without acquiring g_mu or observing torn combinations across queues.
// All writes happen under g_mu via sync().
struct QueueIdleFlags {
    static constexpr uint8_t kPending = 1u << 0;        // g_pending || g_move_pending || g_fuel_pending
    static constexpr uint8_t kProgramWork = 1u << 1;    // pending || !g_keeps.empty()
    static constexpr uint8_t kFuelWork = 1u << 2;       // !g_fuel_pending.empty() || !g_keeps.empty()
    static constexpr uint8_t kMovePending = 1u << 3;    // !g_move_pending.empty()
    static constexpr uint8_t kDone = 1u << 4;           // !g_done.empty()
    static constexpr uint8_t kFuelDone = 1u << 5;       // !g_fuel_done.empty()
    static constexpr uint8_t kMoveDone = 1u << 6;       // !g_move_done.empty()
    static constexpr uint8_t kRefillChanges = 1u << 7;  // any Keep with on_refill && !changed.empty()

    std::atomic<uint8_t> bits{0};

    void sync(bool has_give_take_pending, bool has_fuel_pending, bool has_move_pending, bool has_keeps,
              bool has_done, bool has_fuel_done, bool has_move_done, bool has_refill_changes) {
        const bool any_pending = has_give_take_pending || has_fuel_pending || has_move_pending;
        uint8_t mask = 0;
        if (any_pending) mask |= kPending;
        if (any_pending || has_keeps) mask |= kProgramWork;
        if (has_fuel_pending || has_keeps) mask |= kFuelWork;
        if (has_move_pending) mask |= kMovePending;
        if (has_done) mask |= kDone;
        if (has_fuel_done) mask |= kFuelDone;
        if (has_move_done) mask |= kMoveDone;
        if (has_refill_changes) mask |= kRefillChanges;
        bits.store(mask, std::memory_order_release);
    }

    bool has_pending() const { return (bits.load(std::memory_order_acquire) & kPending) != 0; }
    bool has_program_work() const { return (bits.load(std::memory_order_acquire) & kProgramWork) != 0; }
    bool has_fuel_work() const { return (bits.load(std::memory_order_acquire) & kFuelWork) != 0; }
    bool has_move_pending() const { return (bits.load(std::memory_order_acquire) & kMovePending) != 0; }
    bool has_done() const { return (bits.load(std::memory_order_acquire) & kDone) != 0; }
    bool has_fuel_done() const { return (bits.load(std::memory_order_acquire) & kFuelDone) != 0; }
    bool has_move_done() const { return (bits.load(std::memory_order_acquire) & kMoveDone) != 0; }
    bool has_refill_changes() const { return (bits.load(std::memory_order_acquire) & kRefillChanges) != 0; }
};

}  // namespace kitems::detail

#ifndef KILN_ITEMS_IDLE_GATES_ONLY

#include <windows.h>

#include <algorithm>
#include <memory>
#include <cctype>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <deque>
#include <filesystem>
#include <fstream>
#include <cmath>
#include <mutex>
#include <string>
#include <unordered_map>
#include <vector>

#include "callbacks.h"
#include "engine.h"
#include "transaction_layout.h"
#include "world_program.h"
#include "completed_results.h"
#include "equip.h"
#include "costs.h"
#include "gear.h"
#include "gate_items_front.h"  // the Gate: the old API front-ends tell it what they did (lane G8)
#include "gate_items_live.h"   // the Gate: itemState and inventoryState (lane G8)
#include "scale.h"
#include "item_configs.h"
#include "loot.h"
#include "deposit.h"
#include "salvage.h"
#include "perks.h"
#include "gems.h"
#include "stations.h"
#include "client_bases.h"
#include "client_places.h"
#include "client_items.h"
#include "basestock.h"
#include "container_upgrade.h"
#include "containers.h"
#include "dyes.h"
#include "history.h"
#include "instances.h"
#include "moves.h"
#include "slotmove_logic.h"  // moves within one owner (KILN_ITEMS_MOVE_WITHIN)
#include "names.h"
#include "rename.h"
#include "pide.h"
#include "qualified_code.h"
#include "sets.h"
#include "setsvc.h"
#include "toolwear.h"
#include "storage.h"
#include "storage_guard.h"
#include "wear.h"
#include "game_functions/content.g.h"
#include "game_functions/gameplay.g.h"
#include "game_functions/items.g.h"
#include "game_functions/world.g.h"
#include "kiln_api.h"
#include "services/kiln_hooks.h"
#include "services/kiln_items.h"
#include "services/kiln_items_inventory_kinds.h"
#include "services/kiln_items_layout.h"
#include "services/kiln_items_received.h"
#include "services/kiln_world.h"
#include "../world/transform_layout.h"  // kiln-items.dll keeps its own copy of the transform source
#include "inventory_kinds_logic.h"
#include "xfer.h"
#include "received.h"
#include "fishing.h"
#include "gather.h"
#include "../play_clock.h"

using namespace kitems;

// The managed mirror (managed/services/Kiln.Items/Native.cs) depends on these layouts.
static_assert(sizeof(KilnItemsRequest) == 40 && offsetof(KilnItemsRequest, slot) == 32);
static_assert(sizeof(KilnItemsChange) == 24);
static_assert(sizeof(KilnItemsResult) == 592 && offsetof(KilnItemsResult, changes) == 48 &&
              offsetof(KilnItemsResult, message) == 432);
static_assert(sizeof(KilnItemsSlot) == 32 && offsetof(KilnItemsSlot, state) == 26);
static_assert(sizeof(KilnItemsInventory) == 184 && offsetof(KilnItemsInventory, categories) == 152);
static_assert(sizeof(KilnItemInfo) == 64 && offsetof(KilnItemInfo, name) == 48 && offsetof(KilnItemInfo, item_class) == 42);
static_assert(sizeof(KilnItemsStatus) == 200 && offsetof(KilnItemsStatus, detail) == 40);
static_assert(sizeof(KilnItemsFuelRequest) == 24 && sizeof(KilnItemsFuelChange) == 32);
static_assert(sizeof(KilnItemsFuelResult) == 720 && offsetof(KilnItemsFuelResult, changes) == 48 &&
              offsetof(KilnItemsFuelResult, message) == 560);

static_assert(sizeof(KilnItemsMoveRequest) == 40 && offsetof(KilnItemsMoveRequest, slot) == 24);
// checked moves (0.2.0-dev.31.30): the 40-byte request, then the source and destination witnesses (Kiln.Items' MoveRequest)
static_assert(sizeof(KilnItemsSlotWitness) == 16 && offsetof(KilnItemsSlotWitness, pide) == 8 &&
              sizeof(KilnItemsCheckedMoveRequest) == 72 && offsetof(KilnItemsCheckedMoveRequest, source) == 40 &&
              offsetof(KilnItemsCheckedMoveRequest, destination) == 56);
static_assert(KILN_ITEMS_MOVE_CHECKED == 0x10u && KILN_ITEMS_HAS_CHECKED_MOVE == 0x01u);
static_assert(sizeof(KilnItemsChestMoveRequest) == 96 && offsetof(KilnItemsChestMoveRequest, chest) == 72);
static_assert(KILN_ITEMS_MOVE_CHEST == 0x80u && KILN_ITEMS_HAS_CHEST_MOVE == 0x200u);
static_assert(sizeof(KilnItemsMoveChange) == 32);
static_assert(sizeof(KilnItemsMoveResult) == 736 && offsetof(KilnItemsMoveResult, changes) == 64 &&
              offsetof(KilnItemsMoveResult, message) == 576);
static_assert(sizeof(KilnItemsStatus2) == 216 && offsetof(KilnItemsStatus2, transfers_seen) == 24 &&
              offsetof(KilnItemsStatus2, detail) == 56);
static_assert(sizeof(KilnItemsTransferEvent) == 32 && sizeof(KilnItemsTransferRule) == 32 &&
              sizeof(KilnItemsTransferReport) == 48);
// v4 appends three rows after peek_result; nothing before the v3 end moves.
static_assert(offsetof(KilnItemsApi, peek_result) == 192 && offsetof(KilnItemsApi, read_instances) == 200 &&
              offsetof(KilnItemsApi, instances_status) == 216);
// v5 (0.2.0-dev.27) appends equip and equip_status after instances_status.
static_assert(offsetof(KilnItemsApi, equip) == 224 && offsetof(KilnItemsApi, equip_status) == 232);
// v6 (0.2.0-dev.29) appends the equipment sets after equip_status; a v5 reader's table ends at 240.
static_assert(offsetof(KilnItemsApi, set_capture) == 240 && offsetof(KilnItemsApi, set_release_snapshot) == 248 &&
              offsetof(KilnItemsApi, set_status) == 256 && offsetof(KilnItemsApi, set_plan) == 264 &&
              offsetof(KilnItemsApi, equip_set) == 272 && offsetof(KilnItemsApi, set_cancel) == 280);
// v7 (0.2.0-dev.30, the gem wave) appends socket_roll after set_cancel; a v6 reader's table ends at 288.
static_assert(offsetof(KilnItemsApi, socket_roll) == 288);
// v8 (0.2.0-dev.29.19, the equipment wave) appends gear_write, gear_read and gear_status; a v7 reader's table ends at 296.
static_assert(offsetof(KilnItemsApi, gear_write) == 296 && offsetof(KilnItemsApi, gear_read) == 304 &&
              offsetof(KilnItemsApi, gear_status) == 312);
// v8 (package P5) then appends rarity_rolls and roll_status: a reader built before them sees a table ending at 320.
static_assert(offsetof(KilnItemsApi, rarity_rolls) == 320 && offsetof(KilnItemsApi, roll_status) == 328);
// v8 (package P3) then appends gear_upgrade: a reader built before it sees a table ending at 336.
static_assert(offsetof(KilnItemsApi, gear_upgrade) == 336);
// v8 (package P7) then appends gear_scale, gear_scale_read and scale_status: a reader built before them sees 344.
static_assert(offsetof(KilnItemsApi, gear_scale) == 344 && offsetof(KilnItemsApi, gear_scale_read) == 352 &&
              offsetof(KilnItemsApi, scale_status) == 360);
// v9 (0.2.0-dev.30.3): renaming a container, appended after the scales (a v8 table ends at 368)
static_assert(offsetof(KilnItemsApi, container_rename) == 368 && offsetof(KilnItemsApi, rename_status) == 376 &&
              offsetof(KilnItemsApi, give_equip) == 384);
// 0.2.0-dev.32 (the Gate, lane G8): gear_scale_by appended (a table before it ends at 392)
static_assert(offsetof(KilnItemsApi, gear_scale_by) == 392);
// 0.2.0-dev.32.12 (take-unchanged): read_marked appended (a table before it ends at 400)
static_assert(offsetof(KilnItemsApi, read_marked) == 400 && offsetof(KilnItemsApi, perk_slots_read) == 408 &&
              offsetof(KilnItemsApi, perk_slots_write) == 416 && offsetof(KilnItemsApi, item_configs_read) == 424 &&
              offsetof(KilnItemsApi, item_configs_write) == 432 && offsetof(KilnItemsApi, loot_status) == 440 &&
              offsetof(KilnItemsApi, loot_knowledge_take) == 496 && sizeof(KilnItemsApi) == 576);
static_assert(sizeof(KilnItemsUnmovedTakeRequest) == 56 && offsetof(KilnItemsUnmovedTakeRequest, mark) == 48);
static_assert(KILN_ITEMS_TAKE_UNMOVED == 0x10000u && KILN_ITEMS_HAS_MOVE_MARKS == 0x40u);
static_assert(sizeof(KilnItemsGiveEquipRequest) == 24 && offsetof(KilnItemsEquipResult, reserved) == 80);
static_assert(sizeof(KilnItemsRenameRequest) == 272 && offsetof(KilnItemsRenameRequest, text) == 16);
static_assert(sizeof(KilnItemsRenameResult) == 192 && offsetof(KilnItemsRenameResult, game_error) == 20 &&
              offsetof(KilnItemsRenameResult, changed) == 28 && offsetof(KilnItemsRenameResult, message) == 32);
static_assert(sizeof(KilnItemsRenameStatus) == 184 && offsetof(KilnItemsRenameStatus, pending) == 8 &&
              offsetof(KilnItemsRenameStatus, detail) == 24);
static_assert(sizeof(KilnItemsGearScale) == 32 && offsetof(KilnItemsGearScale, power) == 16 &&
              sizeof(KilnItemsScaleStatus) == 208 && offsetof(KilnItemsScaleStatus, powered) == 24 &&
              offsetof(KilnItemsScaleStatus, detail) == 48);
static_assert(offsetof(KilnItemsGearRequest, durability_max) == 28 && offsetof(KilnItemsGearRequest, durability) == 32 &&
              offsetof(KilnItemsGearRequest, reserved) == 36 && sizeof(KilnItemsGearRequest) == 40);
static_assert(sizeof(KilnItemsUpgradeCost) == 8 && sizeof(KilnItemsUpgradeRequest) == 160 && offsetof(KilnItemsUpgradeRequest, gear) == 24 &&
              offsetof(KilnItemsUpgradeRequest, costs) == 64 && offsetof(KilnItemsUpgradeRequest, payers) == 128 &&
              sizeof(KilnItemsUpgradeResult) == 392 && offsetof(KilnItemsUpgradeResult, paid) == 32 &&
              offsetof(KilnItemsUpgradeResult, have) == 64 && offsetof(KilnItemsUpgradeResult, gear) == 96);
static_assert(sizeof(KilnItemsRarityRoll) == 32 && offsetof(KilnItemsRarityRoll, weights) == 8 &&
              sizeof(KilnItemsRollStatus) == 248 && offsetof(KilnItemsRollStatus, rolled) == 24);
static_assert(sizeof(KilnItemsGearRequest) == 40 && sizeof(KilnItemsGearState) == 44 && sizeof(KilnItemsGearResult) == 296 &&
              offsetof(KilnItemsGearResult, before) == 48 && offsetof(KilnItemsGearResult, after) == 92 &&
              offsetof(KilnItemsGearResult, message) == 136 && sizeof(KilnItemsGearStatus) == 192);
static_assert(sizeof(KilnItemsRequestEx) == 56 && offsetof(KilnItemsRequestEx, dye) == 40 &&
              offsetof(KilnItemsRequestEx, durability) == 44 && sizeof(KilnItemsSocketRoll) == 24);
// 0.2.0-dev.32.11: the replacement a mod declares (KILN_ITEMS_REPLACE_LINKED)
static_assert(sizeof(KilnItemsReplaceRequest) == 72 && offsetof(KilnItemsReplaceRequest, old_item) == 56 &&
              offsetof(KilnItemsReplaceRequest, old_stamp) == 60 && offsetof(KilnItemsReplaceRequest, old_socket) == 64 &&
              offsetof(KilnItemsReplaceRequest, reserved) == 68);
static_assert(KILN_ITEMS_REPLACE_SOCKET_NONE == 0u && KILN_ITEMS_REPLACE_SOCKET_EMPTY == 1u);
static_assert(KILN_ITEMS_REPLACE_LINKED == 0x4000u && KILN_ITEMS_HAS_REPLACE_LINKED == 0x10u);
// 1.0 (GitHub #416): a whole plain stack replaced (KILN_ITEMS_REPLACE_STACK)
static_assert(sizeof(KilnItemsStackReplaceRequest) == 72 && offsetof(KilnItemsStackReplaceRequest, old_item) == 56 &&
              offsetof(KilnItemsStackReplaceRequest, old_count) == 60 && offsetof(KilnItemsStackReplaceRequest, reserved) == 64);
static_assert(KILN_ITEMS_REPLACE_STACK == 0x20000u && KILN_ITEMS_HAS_REPLACE_STACK == 0x100u);
// 0.2.0-dev.32.11 (checked-take): a take that never destroys a socketed gem
static_assert(sizeof(KilnItemsCheckedTakeRequest) == 48 && offsetof(KilnItemsCheckedTakeRequest, stamp) == 40 &&
              offsetof(KilnItemsCheckedTakeRequest, reserved) == 44);
static_assert(KILN_ITEMS_TAKE_CHECKED == 0x8000u && KILN_ITEMS_HAS_CHECKED_TAKE == 0x20u && KILN_ITEMS_GEM_SOCKETED == 11);
static_assert(sizeof(KilnSetRequestV1) == 56 && offsetof(KilnSetRequestV1, entries) == 16 && offsetof(KilnSetRequestV1, process_session) == 40);
static_assert(sizeof(KilnSetSlotValueV1) == 32 && sizeof(KilnSetChangeV1) == 72);
static_assert(sizeof(KilnSetResultV1) == 1760 && offsetof(KilnSetResultV1, ticket) == 16 && offsetof(KilnSetResultV1, player) == 48 &&
              offsetof(KilnSetResultV1, reason) == 64 && offsetof(KilnSetResultV1, changes) == 320);
static_assert(sizeof(KilnItemsEquipRequest) == 32 && offsetof(KilnItemsEquipRequest, slot) == 16 &&
              offsetof(KilnItemsEquipRequest, pide) == 24);
static_assert(sizeof(KilnItemsEquipResult) == 256 && offsetof(KilnItemsEquipResult, item) == 32 &&
              offsetof(KilnItemsEquipResult, from) == 48 && offsetof(KilnItemsEquipResult, replaced_to) == 72 &&
              offsetof(KilnItemsEquipResult, message) == 96);
static_assert(sizeof(KilnItemsEquipStatus) == 192 && offsetof(KilnItemsEquipStatus, done) == 16 &&
              offsetof(KilnItemsEquipStatus, detail) == 32);
static_assert(sizeof(KilnItemsInstance) == 88 && offsetof(KilnItemsInstance, slot) == 16 &&
              offsetof(KilnItemsInstance, holder) == 24 && offsetof(KilnItemsInstance, count) == 36 &&
              offsetof(KilnItemsInstance, dye) == 60 && offsetof(KilnItemsInstance, gem) == 68);
static_assert(sizeof(KilnItemsInstancesStatus) == 208 && offsetof(KilnItemsInstancesStatus, detail) == 48);

namespace {

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnWorldApi* g_world_api = nullptr;  // kiln.world, when it is there and registration went through it
std::atomic<const KilnWorldApi*> g_world_service{nullptr};  // cached kiln.world v1 lookup (on_ready) for on_pre / toolwear
KilnHandle g_world_program = 0;
ItemsWorldPrograms g_world_programs;  // core plus the optional gem-aware variant

constexpr const char* kName = "kiln.items";
constexpr const char* kProgramName = "kiln_items";
constexpr uint32_t kMaxPending = 1024;
constexpr uint32_t kPerUpdate = 16;       // transactions per sim step
constexpr uint64_t kTimeoutMs = 10000;    // a request the program did not run is answered DROPPED
constexpr uint32_t kMaxCount = 100000;

void logf(int level, const char* fmt, ...) {
    char b[768];
    va_list ap;
    va_start(ap, fmt);
    const int n = std::vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    if (g_api && n > 0) g_api->log(g_owner, level, KilnStr{b, static_cast<size_t>(std::min(n, int(sizeof b) - 1))});
}
#define LOGI(...) logf(KILN_LOG_INFO, __VA_ARGS__)
#define LOGW(...) logf(KILN_LOG_WARN, __VA_ARGS__)
#define LOGE(...) logf(KILN_LOG_ERROR, __VA_ARGS__)

// ============================================================================================= state ===========

void selftest_pre(uint64_t step);
void selftest_init();

std::atomic<int> g_program{KILN_ITEMS_PROGRAM_NONE};
std::atomic<uintptr_t> g_world{0};       // the server world (from the program's job: storage - world.storage)
std::atomic<void*> g_registry{nullptr};  // g38_items::ItemRegistry of that world
std::atomic<uint64_t> g_updates{0};
std::atomic<uint64_t> g_step{0};
std::atomic<uint64_t> g_last_update_step{0};
std::atomic<uint64_t> g_commits{0}, g_rollbacks{0};
std::atomic<uint64_t> g_next_ticket{1};
std::mutex g_detail_mu;
char g_detail[160] = "starting";

void set_detail(const char* s) {
    std::lock_guard lock(g_detail_mu);
    std::snprintf(g_detail, sizeof g_detail, "%s", s);
}

void broken(const char* why) {
    if (g_program.exchange(KILN_ITEMS_PROGRAM_BROKEN) != KILN_ITEMS_PROGRAM_BROKEN)
        LOGE("give/take are off until the server, or the hosting player's game, restarts: %s", why);
    set_detail(why);
}

struct Request {
    uint64_t ticket;
    KilnOwner owner;
    Job job;
    uint64_t submitted;  // step
    uint64_t at_ms = 0;  // kiln::play_clock when it was queued
};
struct Callback {
    KilnItemsDoneFn fn;
    void* user;
    KilnOwner owner;
    bool* caller_pending = nullptr;
    KilnItemsFuelDoneFn fuel_fn = nullptr;  // fuel requests
    KilnItemsMoveDoneFn move_fn = nullptr;  // move requests
};
struct MoveRequest {
    uint64_t ticket;
    KilnOwner owner;
    MoveJob job;
    uint64_t submitted;
    uint64_t at_ms = 0;
};
struct FuelRequest {
    uint64_t ticket;
    KilnOwner owner;
    FuelJob job;
    uint64_t submitted;
    uint64_t at_ms = 0;
};
struct Keep {
    uint64_t handle;
    KilnOwner owner;
    FuelJob job;
    KilnItemsFuelKeepFn on_refill = nullptr;
    void* user = nullptr;
    double rate = 0;   // ADD: units per second of game time
    double acc = 0;    // ADD: units owed, carried between steps
    std::vector<KilnItemsFuelChange> changed;  // since the last Pre (per container: first before, last after)
};

constexpr uint32_t kFuelPerUpdate = 64;  // fuel requests per sim step (cheap: no transaction)
constexpr uint32_t kMovesPerUpdate = 8;  // moves per sim step (each is a transaction)
constexpr uint32_t kMaxKeeps = 256;

std::mutex g_mu;  // guards the containers below; never held while calling the game or a callback
std::deque<Request> g_pending;
kitems::CompletedResults<KilnItemsResult> g_done;
std::unordered_map<uint64_t, Callback> g_callbacks;
std::deque<FuelRequest> g_fuel_pending;
std::vector<KilnItemsFuelResult> g_fuel_done;
std::deque<MoveRequest> g_move_pending;
std::vector<KilnItemsMoveResult> g_move_done;
std::atomic<uint64_t> g_moves_done{0};
std::vector<Keep> g_keeps;
kitems::detail::QueueIdleFlags g_queue_flags;
std::atomic<uint64_t> g_fuel_writes{0};   // containers changed by requests and keeps
std::atomic<uint32_t> g_keep_count{0};
std::atomic<uint32_t> g_step_dt_bits{0};    // float seconds of game time the current step covers (Pre)

void sync_queue_flags_locked() {
    bool refill_changes = false;
    for (const Keep& k : g_keeps)
        if (k.on_refill && !k.changed.empty()) {
            refill_changes = true;
            break;
        }
    g_queue_flags.sync(!g_pending.empty(), !g_fuel_pending.empty(), !g_move_pending.empty(), !g_keeps.empty(),
                       !g_done.empty(), !g_fuel_done.empty(), !g_move_done.empty(), refill_changes);
}

uint8_t* g_tx = nullptr;  // one InventoryTx (the program is serial: it writes other entities' inventories)

// ============================================================================================= program =========

// The engine's ProgramDesc (0x188 bytes; docs/re/items.md "Program"). Used only without kiln.world.
struct NameRef {
    const char* s;
    uint64_t n;
};
struct NameList {
    const NameRef* p;
    uint64_t n;
};
struct ProgramDesc {
    NameRef name;
    void* update;
    NameList tpl, tpl_opt, read, read_opt, write, write_opt, add, remove;
    NameList sys_read;
    uint64_t sys_read_opt;
    NameList sys_write;
    uint64_t sys_write_opt, sys_write_parallel;
    NameList other_tpl, other_read, other_write, other_write_unser, with, without, any_of, all_write, all_read;
    NameList events_in, events_out;
    uint32_t flags, interval;
};
static_assert(sizeof(ProgramDesc) == 0x188);
static_assert(offsetof(ProgramDesc, sys_read) == 0x98 && offsetof(ProgramDesc, sys_write) == 0xB0);
static_assert(offsetof(ProgramDesc, other_write) == 0xF0 && offsetof(ProgramDesc, events_out) == 0x170);
static_assert(offsetof(ProgramDesc, flags) == 0x180 && offsetof(ProgramDesc, interval) == 0x184);

#define NR(s) NameRef{s, sizeof(s) - 1}
const NameRef kSysRead[] = {NR("BalancingRegistry"), NR("g38_items::ItemRegistry"), NR("impact::AttributeRegistry")};
const NameRef kSysWrite[] = {NR("KnowledgeTriggerQueue")};
// Engine order (ascending "keen::ecs::<name>"); the service still matches accessors by type index.
const NameRef kOtherWrite[] = {NR("Fuel"),      NR("Inventory"),         NR("InventoryEmptyState"), NR("InventorySetup"),
                               NR("ItemState"), NR("OwnerRelationship"), NR("SlotSelection")};
const NameRef kEventsOut[] = {NR("InventoryFull"), NR("PickupEvent")};
// gem-slot-replace: read-only access to the old item's gem slot for a declared replacement (engine.cpp replace_socket_ok),
// declared in a separate optional kiln.world program (world_program.h). The original program never requires it; the
// own registration's fixed iterator layout stays as it is. Without the accessor only gear with a gem slot is refused.
const NameRef kOtherRead[] = {NR("WeaponGemSlot")};
ProgramDesc g_desc{};

// Iterator slots of the four singletons (sys-read order, then sys-write), the 7 accessors and the 2 event senders.
int g_sing_slots[4] = {1, 2, 3, 4};
int g_acc_slots[A_COUNT] = {5, 6, 7, 8, 9, 10, 11};
int g_ev_slots[2] = {12, 13};
int g_socket_slot = -1;  // WeaponGemSlot (other read, kiln.world only); -1: none
bool g_socket_logged = false;
bool g_slots_ready = false;
KilnHandle g_slots_program = 0;

Access g_access;       // verified accessors (stable across updates)
bool g_verified = false;

void KILN_CALL world_update(KilnProgramCtx* ctx, void* user);
void __fastcall own_update(void* ctx);

bool guarded_iter_begin(void* ctx, uint64_t* it, uint32_t size, unsigned long* code) {
    const auto r = kiln::gate::functions::world::iterBegin::call(g_owner, ctx, it, size);
    if (!r.ok()) {
        *code = static_cast<unsigned long>(r.status);
        return false;
    }
    return true;
}

bool resolve_world_slots(KilnHandle program) {
    if (g_slots_ready && g_slots_program == program) return true;
    const char* sing[4] = {"BalancingRegistry", "g38_items::ItemRegistry", "impact::AttributeRegistry",
                           "KnowledgeTriggerQueue"};
    for (int i = 0; i < 4; ++i)
        g_sing_slots[i] = g_world_api->program_slot(program, KILN_SLOT_SINGLETON,
                                                    KilnStr{sing[i], std::strlen(sing[i])});
    for (int i = 0; i < A_COUNT; ++i)
        g_acc_slots[i] = g_world_api->program_slot(program, KILN_SLOT_OTHER_WRITE,
                                                   KilnStr{kOtherWrite[i].s, kOtherWrite[i].n});
    for (int i = 0; i < 2; ++i)
        g_ev_slots[i] = g_world_api->program_slot(program, KILN_SLOT_EVENT_OUT,
                                                  KilnStr{kEventsOut[i].s, kEventsOut[i].n});
    for (int s : g_sing_slots) if (s < 1 || s >= 64) return false;
    for (int s : g_acc_slots) if (s < 1 || s >= 64) return false;
    for (int s : g_ev_slots) if (s < 1 || s >= 64) return false;
    // optional: without it only a declared replacement of gear with a gem slot is refused
    g_socket_slot = g_world_api->program_slot(program, KILN_SLOT_OTHER_READ, KilnStr{kOtherRead[0].s, kOtherRead[0].n});
    if (g_socket_slot < 1 || g_socket_slot >= 64) g_socket_slot = -1;
    g_slots_program = program;
    g_slots_ready = true;
    return true;
}

// Fuel requests (up to kFuelPerUpdate) and every keep-full entry. They run before the give/take batch of the same
// update; the program is appended after the game's programs that write Fuel (impact_simulation, actor_interaction),
// so a keep-full write lands after this step's pours and fills.
void run_fuel_jobs(const Access& a) {
    if (!E.fuel_ok || !g_queue_flags.has_fuel_work()) return;
    FuelRequest batch[kFuelPerUpdate];
    uint32_t n = 0;
    std::vector<Keep> keeps;
    {
        std::lock_guard lock(g_mu);
        while (n < kFuelPerUpdate && !g_fuel_pending.empty()) {
            batch[n++] = g_fuel_pending.front();
            g_fuel_pending.pop_front();
        }
        if (!g_keeps.empty()) keeps = g_keeps;
        if (n > 0) sync_queue_flags_locked();
    }
    if (n == 0 && keeps.empty()) return;
    const uint64_t step = g_step.load();
    std::vector<KilnItemsFuelResult> results(n);
    for (uint32_t i = 0; i < n; ++i) {
        KilnItemsFuelResult& res = results[i];
        std::memset(&res, 0, sizeof res);
        res.size = sizeof res;
        res.ticket = batch[i].ticket;
        res.entity = batch[i].job.r.entity;
        res.item = batch[i].job.r.item;
        res.flags = batch[i].job.r.flags;
        res.steps = static_cast<uint32_t>(step - batch[i].submitted);
        if (g_program.load() == KILN_ITEMS_PROGRAM_BROKEN) {
            res.status = KILN_ITEMS_UNAVAILABLE;
            std::snprintf(res.message, sizeof res.message, "kiln.items' program was switched off (see kiln.log)");
            continue;
        }
        unsigned long code = 0;
        NoteLease note;  // 07 S7: what a component watch is told (only while something is watched)
        if (note_wanted()) note.begin(a, &batch[i].job.r.entity, 1);
        if (!run_fuel(a, batch[i].job, &res, &code)) {
            res.status = KILN_ITEMS_UNAVAILABLE;
            res.change_count = 0;
            std::snprintf(res.message, sizeof res.message, "the Fuel write faulted (0x%08lx)", code);
            char b[160];
            std::snprintf(b, sizeof b, "a Fuel write faulted (0x%08lx) on entity %u", code, res.entity);
            broken(b);
            continue;
        }
        if (note) note.end(a);
        if (!(res.flags & KILN_ITEMS_FUEL_DRY_RUN)) g_fuel_writes.fetch_add(res.changed, std::memory_order_relaxed);
    }
    float dt;
    {
        const uint32_t bits = g_step_dt_bits.load(std::memory_order_relaxed);
        std::memcpy(&dt, &bits, 4);
    }
    struct Done {
        uint64_t handle;
        double acc;
        KilnItemsFuelResult res;
    };
    std::vector<Done> kept;
    for (Keep& k : keeps) {
        if (g_program.load() == KILN_ITEMS_PROGRAM_BROKEN) break;
        FuelJob job = k.job;
        double acc = k.acc;
        if (job.r.flags & KILN_ITEMS_FUEL_ADD) {
            acc += k.rate * dt;
            const double whole = std::floor(acc);
            if (whole < 1.0) {
                kept.push_back(Done{k.handle, acc, {}});
                continue;
            }
            job.r.units = whole > 1.0e9 ? 1000000000 : static_cast<int32_t>(whole);
            acc -= whole;
        }
        KilnItemsFuelResult res{};
        unsigned long code = 0;
        NoteLease note;  // 07 S7
        if (note_wanted()) note.begin(a, &job.r.entity, 1);
        if (!run_fuel(a, job, &res, &code)) {
            char b[160];
            std::snprintf(b, sizeof b, "a keep-full Fuel write faulted (0x%08lx) on entity %u", code, k.job.r.entity);
            broken(b);
            break;
        }
        if (note) note.end(a);
        if (res.changed == 0 && (job.r.flags & KILN_ITEMS_FUEL_ADD)) acc = 0;  // all at the level: owe nothing
        g_fuel_writes.fetch_add(res.changed, std::memory_order_relaxed);
        kept.push_back(Done{k.handle, acc, res});
    }
    std::lock_guard lock(g_mu);
    for (auto& r : results) g_fuel_done.push_back(r);
    for (const Done& d : kept) {
        for (Keep& k : g_keeps) {
            if (k.handle != d.handle) continue;
            k.acc = d.acc;
            if (!k.on_refill) break;
            for (uint32_t i = 0; i < d.res.change_count; ++i) {
                const KilnItemsFuelChange& c = d.res.changes[i];
                bool merged = false;
                for (auto& e : k.changed)
                    if (e.container == c.container) {
                        e.after = c.after;
                        e.max = c.max;
                        merged = true;
                    }
                if (!merged && k.changed.size() < 64) k.changed.push_back(c);
            }
            break;
        }
    }
    sync_queue_flags_locked();
}

// Moves (up to kMovesPerUpdate): each is a transaction of its own (the game's slot transfer, or its quick stack / move
// all), committed here, so the item entities move with their stacks inside the game's own commit.
void run_move_jobs(const Access& a) {
    if (!E.move_ok || !g_queue_flags.has_move_pending()) return;
    MoveRequest batch[kMovesPerUpdate];
    uint32_t n = 0;
    {
        std::lock_guard lock(g_mu);
        while (n < kMovesPerUpdate && !g_move_pending.empty()) {
            batch[n++] = g_move_pending.front();
            g_move_pending.pop_front();
        }
        if (n > 0) sync_queue_flags_locked();
    }
    if (n == 0) return;
    const uint64_t step = g_step.load();
    std::vector<KilnItemsMoveResult> results(n);
    for (uint32_t i = 0; i < n; ++i) {
        KilnItemsMoveResult& res = results[i];
        std::memset(&res, 0, sizeof res);
        res.size = sizeof res;
        res.ticket = batch[i].ticket;
        res.from = batch[i].job.r.from;
        res.to = batch[i].job.r.to;
        res.kind = batch[i].job.r.kind;
        res.flags = batch[i].job.r.flags;
        res.steps = static_cast<uint32_t>(step - batch[i].submitted);
        if (g_program.load() == KILN_ITEMS_PROGRAM_BROKEN) {
            res.status = KILN_ITEMS_UNAVAILABLE;
            std::snprintf(res.message, sizeof res.message, "kiln.items' program was switched off (see kiln.log)");
            continue;
        }
        unsigned long code = 0;
        ReceivedTag request(batch[i].owner, batch[i].ticket);  // items received: whose move this commit is
        NoteLease note;  // 07 S7
        if (note_wanted()) {
            const KilnEntity holders[2] = {batch[i].job.r.from, batch[i].job.r.to};
            note.begin(a, holders, 2);
        }
        if (!run_move(a, batch[i].job, g_tx, &res, &code)) {
            if (!(res.flags & KILN_ITEMS_MOVE_CHEST)) abandon_tx(g_tx); // the chest path owns its fault cleanup
            res.status = KILN_ITEMS_UNAVAILABLE;
            res.done = 0;
            res.change_count = 0;
            std::snprintf(res.message, sizeof res.message, "the game's inventory transaction faulted (0x%08lx)", code);
            char b[160];
            std::snprintf(b, sizeof b, "the game's inventory transaction faulted (0x%08lx) on a move of kind %u from %u to %u",
                          code, res.kind, res.from, res.to);
            broken(b);
            continue;
        }
        if (note) note.end(a);
        const bool moved = (res.status == KILN_ITEMS_DONE || res.status == KILN_ITEMS_PARTIAL) &&
                           !(res.flags & KILN_ITEMS_MOVE_DRY_RUN);
        if (moved) {
            g_commits.fetch_add(1);
            g_moves_done.fetch_add(1);
        } else {
            g_rollbacks.fetch_add(1);
        }
    }
    std::lock_guard lock(g_mu);
    for (auto& r : results) g_move_done.push_back(r);
    sync_queue_flags_locked();
}

// lab only (notes_lab(), kiln/data/kiln.items/notes-lab): what the component watch note costs a give/take job, logged
// per 200 jobs (07 S7 review: an unrelated watch must not make every job copy its holder's tree). Program thread.
uint64_t lab_now_ns() {
    LARGE_INTEGER c, f;
    QueryPerformanceCounter(&c);
    QueryPerformanceFrequency(&f);
    return static_cast<uint64_t>(static_cast<double>(c.QuadPart) * 1e9 / static_cast<double>(f.QuadPart));
}
struct NotesLabSample {
    uint64_t job_ns, note_ns;
    uint32_t copied;
    bool wanted;
};
std::vector<NotesLabSample> g_notes_lab;
uint64_t g_notes_lab_step = 0;
void notes_lab_flush();
// A block ends at 200 jobs, or before a job that comes more than 30 steps after the last one (the lab's next scenario).
void notes_lab_add(uint64_t step, uint64_t job_ns, uint64_t note_ns, uint32_t copied, bool wanted) {
    if (!g_notes_lab.empty() && step > g_notes_lab_step + 30) notes_lab_flush();
    g_notes_lab_step = step;
    g_notes_lab.push_back({job_ns, note_ns, copied, wanted});
    if (g_notes_lab.size() >= 200) notes_lab_flush();
}
void notes_lab_flush() {
    std::vector<uint64_t> job, note;
    uint32_t noted = 0, copied_all = 0;
    for (const auto& x : g_notes_lab) {
        job.push_back(x.job_ns);
        note.push_back(x.note_ns);
        noted += x.wanted ? 1u : 0u;
        copied_all += x.copied;
    }
    std::sort(job.begin(), job.end());
    std::sort(note.begin(), note.end());
    auto at = [](const std::vector<uint64_t>& v, double q) { return static_cast<double>(v[static_cast<size_t>(q * static_cast<double>(v.size() - 1))]) / 1000.0; };
    uint32_t pooled = 0;
    uint64_t extra = 0;
    note_pool_stats(&pooled, &extra);
    LOGI("kiln.items: notes-lab: %zu give/take job(s), %u while something was watched: job p50 %.1f us p99 %.1f us max %.1f us; "
         "note p50 %.2f us p99 %.2f us max %.2f us; %u component(s) copied; %u pooled note(s), %llu made outside the pool",
         g_notes_lab.size(), noted, at(job, 0.5), at(job, 0.99), at(job, 1.0), at(note, 0.5), at(note, 0.99), at(note, 1.0), copied_all,
         pooled, static_cast<unsigned long long>(extra));
    g_notes_lab.clear();
}

// One update of the program: verify once, then run up to kPerUpdate queued transactions.
void program_body(void* ctx, const uint64_t* it) {
    g_updates.fetch_add(1, std::memory_order_relaxed);
    g_last_update_step.store(g_step.load(std::memory_order_relaxed), std::memory_order_relaxed);
    if (g_program.load(std::memory_order_relaxed) == KILN_ITEMS_PROGRAM_BROKEN) return;
    if (g_verified && !g_queue_flags.has_program_work() && !storage_work()) return;  // idle steps take no lock
    unsigned long code = 0;
    Access a{};
    bool ok = false;
    char why[160] = "";
    if (!verify_access(it, g_sing_slots, g_acc_slots, g_ev_slots, ctx, &a, &ok, why, &code)) {
        char b[160];
        std::snprintf(b, sizeof b, "checking the program's iterator faulted (0x%08lx)", code);
        return broken(b);
    }
    if (!ok) return broken(why);
    if (!g_verified) {
        g_verified = true;
        g_access = a;
        g_world.store(reinterpret_cast<uintptr_t>(a.storage) - static_cast<uintptr_t>(E.world_storage));
        g_registry.store(a.items);
        g_program.store(KILN_ITEMS_PROGRAM_RUNNING);
        set_detail("running");
        LOGI("program %s runs: accessors verified against the world's component map (Fuel %u, Inventory %u, "
             "InventoryEmptyState %u, InventorySetup %u, ItemState %u, OwnerRelationship %u, SlotSelection %u), "
             "item registry %p, knowledge queue %s",
             kProgramName, *reinterpret_cast<uint16_t*>(a.acc[A_FUEL]), *reinterpret_cast<uint16_t*>(a.acc[A_INVENTORY]),
             *reinterpret_cast<uint16_t*>(a.acc[A_EMPTY]), *reinterpret_cast<uint16_t*>(a.acc[A_SETUP]),
             *reinterpret_cast<uint16_t*>(a.acc[A_ITEMSTATE]), *reinterpret_cast<uint16_t*>(a.acc[A_OWNER]),
             *reinterpret_cast<uint16_t*>(a.acc[A_SLOTSEL]), a.items, a.knowledge ? "yes" : "missing");
    } else {
        for (int i = 0; i < A_COUNT; ++i)
            if (a.acc[i] != g_access.acc[i] || a.items != g_access.items) return broken("the program's accessors changed");
    }

    a.socket = g_socket_slot > 0 ? socket_accessor(a, it[g_socket_slot]) : 0;
    if (!g_socket_logged) {
        g_socket_logged = true;
        if (a.socket)
            LOGI("program %s: WeaponGemSlot read accessor verified (type %u): Items.Replace takes gear with an empty gem slot",
                 kProgramName, *reinterpret_cast<uint16_t*>(a.socket));
        else
            LOGW("program %s: no verified WeaponGemSlot read accessor (%s): Items.Replace refuses gear with a gem slot",
                 kProgramName, g_socket_slot > 0 ? "its type index is not the world's WeaponGemSlot" : "not declared or own registration");
    }

    ReceivedTag kiln_work(0, 0);  // items received (0.2.0-dev.32.11): this program's commits are kiln.items'
    storage_program(a);
    run_fuel_jobs(a);
    run_move_jobs(a);

    Request batch[kPerUpdate];
    uint32_t n = 0;
    {
        std::lock_guard lock(g_mu);
        while (n < kPerUpdate && !g_pending.empty()) {
            batch[n++] = g_pending.front();
            g_pending.pop_front();
        }
        if (n > 0) sync_queue_flags_locked();
    }
    if (n == 0) return;
    KilnItemsResult results[kPerUpdate];
    const uint64_t step = g_step.load();
    for (uint32_t i = 0; i < n; ++i) {
        KilnItemsResult& res = results[i];
        std::memset(&res, 0, sizeof res);
        res.size = sizeof res;
        res.ticket = batch[i].ticket;
        res.entity = batch[i].job.r.entity;
        res.item = batch[i].job.r.item;
        res.requested = batch[i].job.r.count;
        res.flags = batch[i].job.r.flags;
        res.steps = static_cast<uint32_t>(step - batch[i].submitted);
        if (g_program.load() == KILN_ITEMS_PROGRAM_BROKEN) {
            res.status = KILN_ITEMS_UNAVAILABLE;
            std::snprintf(res.message, sizeof res.message, "give/take were switched off (see kiln.log)");
            continue;
        }
        code = 0;
        if (batch[i].job.r.flags & KILN_ITEMS_RECIPE)
            a.recipes = reinterpret_cast<void*>(g_api->singleton(g_api->server_world(), KilnStr{"g38_items::RecipeRegistry", 25}));
        const bool lab = notes_lab();
        const uint64_t t0 = lab ? lab_now_ns() : 0;
        ReceivedTag request(batch[i].owner, batch[i].ticket);  // items received: whose give/take this commit is
        NoteLease note;  // 07 S7
        const bool wanted = note_wanted();
        if (wanted) note.begin(a, &batch[i].job.r.entity, 1);
        const uint64_t t1 = lab ? lab_now_ns() : 0;
        if (!run_job(a, batch[i].job, g_tx, &res, &code)) {
            abandon_tx(g_tx);
            res.status = KILN_ITEMS_UNAVAILABLE;
            res.done = 0;
            res.change_count = 0;
            std::snprintf(res.message, sizeof res.message, "the game's inventory transaction faulted (0x%08lx)", code);
            char b[160];
            std::snprintf(b, sizeof b, "the game's inventory transaction faulted (0x%08lx) on %s of item 0x%08x for %u",
                          code, batch[i].job.take ? "take" : "give", res.item, res.entity);
            broken(b);
            continue;
        }
        const uint64_t t2 = lab ? lab_now_ns() : 0;
        if (note) note.end(a);
        if (lab) notes_lab_add(step, lab_now_ns() - t0, (t1 - t0) + (lab_now_ns() - t2), note.copied(), wanted);
        const bool committed = (res.status == KILN_ITEMS_DONE || res.status == KILN_ITEMS_PARTIAL) &&
                               !(res.flags & KILN_ITEMS_DRY_RUN);
        (committed ? g_commits : g_rollbacks).fetch_add(1);
    }
    std::lock_guard lock(g_mu);
    for (uint32_t i = 0; i < n; ++i) g_done.push_back(results[i]);
    sync_queue_flags_locked();
}

bool guarded_body(void* ctx, const uint64_t* it, unsigned long* code) {
    __try {
        program_body(ctx, it);
        return true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void update_common(void* ctx, uint64_t* it) {
    unsigned long code = 0;
    if (!guarded_body(ctx, it, &code)) {
        char b[160];
        std::snprintf(b, sizeof b, "the program update faulted (0x%08lx)", code);
        broken(b);
    }
}

// kiln.world raw update (once per step: a SYSTEM program).
void KILN_CALL world_update(KilnProgramCtx* ctx, void* user) {
    const KilnHandle program = g_world_programs.for_update(g_world_api, user);
    if (!program) return;  // the other variant owns this step's queue
    if (g_program.load() == KILN_ITEMS_PROGRAM_BROKEN && g_verified) return;
    if (!resolve_world_slots(program)) return broken("kiln.world did not report the program's iterator slots");
    alignas(16) uint64_t it[64] = {};
    if (g_world_api->iter_begin(ctx, it, sizeof it) != KILN_OK) return broken("kiln.world iter_begin refused");
    update_common(ctx, it);
}

// Engine update, own registration (iterator: [ctx][4 singletons][7 accessors][2 event senders]).
void __fastcall own_update(void* ctx) {
    if (g_program.load() == KILN_ITEMS_PROGRAM_BROKEN && g_verified) return;
    alignas(16) uint64_t it[64] = {};
    unsigned long code = 0;
    if (!guarded_iter_begin(ctx, it, sizeof it, &code)) {
        char b[160];
        std::snprintf(b, sizeof b, "IterBegin faulted (0x%08lx)", code);
        return broken(b);
    }
    update_common(ctx, it);
}

int64_t g_storage_kind = -1;  // storage.kind (core constant); -1 = unknown

// RegisterAllPrograms runs for every world a game client creates (client and prediction worlds too): kiln_items is a
// server-world program.
bool server_world_kind(uintptr_t world) {
    if (g_storage_kind < 0 || !world) return true;
    return *reinterpret_cast<const uint8_t*>(world + static_cast<uintptr_t>(E.world_storage + g_storage_kind)) == 0;
}

void on_register_all(uintptr_t world) {
    if (!server_world_kind(world)) {
        LOGI("RegisterAllPrograms for a world of kind %u: not the server world; no kiln_items program there",
             *reinterpret_cast<const uint8_t*>(world + static_cast<uintptr_t>(E.world_storage + g_storage_kind)));
        return;
    }
    int outcome = 0;
    char why[160] = "";
    unsigned long code = 0;
    if (!register_program(world, &g_desc, &outcome, why, &code)) {
        LOGE("registering program %s faulted (0x%08lx)", kProgramName, code);
        g_program.store(KILN_ITEMS_PROGRAM_NONE);
        set_detail("registering the program faulted");
        return;
    }
    if (!outcome) {
        LOGE("program %s not registered: %s", kProgramName, why);
        g_program.store(KILN_ITEMS_PROGRAM_NONE);
        set_detail(why);
        return;
    }
    g_program.store(KILN_ITEMS_PROGRAM_ACTIVE);
    set_detail("program registered, not run yet");
    LOGI("program %s registered into the server world (own registration)", kProgramName);
}

bool register_own() {
    if (!E.program_ok) return false;
    g_desc.name = NameRef{kProgramName, std::strlen(kProgramName)};
    g_desc.update = reinterpret_cast<void*>(&own_update);
    g_desc.sys_read = NameList{kSysRead, 3};
    g_desc.sys_write = NameList{kSysWrite, 1};
    g_desc.sys_write_opt = 1;  // KnowledgeTriggerQueue may be missing (slot NULL), as for inventory_actions
    g_desc.other_write = NameList{kOtherWrite, A_COUNT};
    g_desc.events_out = NameList{kEventsOut, 2};
    g_desc.flags = 0x4 | 0x10;  // system program (no entity query), not in a client's prediction world
    g_desc.interval = 1;
    auto sub = kiln::gate::functions::world::registerAllPrograms::after(
        g_owner,
        [](const kiln::gate::functions::world::registerAllPrograms::AfterEvent& ev) {
            on_register_all(reinterpret_cast<uintptr_t>(ev.world));
        },
        0, 0, "items/RegisterAllPrograms");
    if (!sub) {
        LOGE("hooking RegisterAllPrograms failed (status %d)", static_cast<int>(sub.status()));
        return false;
    }
    sub.detach();
    g_program.store(KILN_ITEMS_PROGRAM_PENDING);
    set_detail("waiting for the server world");
    LOGI("program %s: own registration (kiln.world not used), hooked RegisterAllPrograms", kProgramName);
    return true;
}

bool register_with_world(const KilnWorldApi* w) {
    const KilnResult rc = g_world_programs.register_with(w, g_owner, &world_update);  // kiln.world copies both descriptors
    if (rc != KILN_OK) {
        LOGW("kiln.world refused program %s (%d)", kProgramName, rc);
        return false;
    }
    g_world_api = w;
    g_world_program = g_world_programs.core;
    g_program.store(KILN_ITEMS_PROGRAM_PENDING);
    set_detail("waiting for the server world (kiln.world)");
    LOGI("program %s registered through kiln.world", kProgramName);
    return true;
}

// ============================================================================================= catalog =========

struct Item {
    KilnItemInfo info;
    std::string name;
};
std::vector<Item> g_items;                          // sorted by name; immutable once published
std::unordered_map<uint32_t, uint32_t> g_by_id;     // id -> index
std::unordered_map<std::string, uint32_t> g_by_name, g_by_lower;
std::atomic<bool> g_catalog{false};
uint32_t g_reg_seen = 0, g_reg_stable = 0;

std::string lower(std::string_view s) {
    std::string r(s);
    for (char& c : r) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return r;
}

void build_catalog() {
    void* reg = g_registry.load();
    if (!reg || g_catalog.load()) return;
    unsigned long code = 0;
    uint32_t count = 0;
    if (!registry_count(reg, &count, &code)) {
        LOGE("reading the item registry faulted (0x%08lx); no catalog", code);
        g_registry.store(nullptr);
        return;
    }
    if (count == 0 || count != g_reg_seen) {
        g_reg_seen = count;
        g_reg_stable = 0;
        return;
    }
    if (++g_reg_stable < 6) return;  // unchanged for 6 checks (~2 s): the registry has loaded
    std::vector<RawItem> raw(count + 64);
    uint32_t n = 0;
    if (!copy_registry(reg, raw.data(), static_cast<uint32_t>(raw.size()), &n, &code)) {
        LOGE("copying the item registry faulted (0x%08lx); no catalog", code);
        g_registry.store(nullptr);
        return;
    }
    uint32_t named = 0, guid_ok = 0;
    std::vector<Item> items;
    items.reserve(n);
    for (uint32_t i = 0; i < n; ++i) {
        const RawItem& r = raw[i];
        Item it{};
        it.info.size = sizeof(KilnItemInfo);
        it.info.id = r.id;
        std::memcpy(it.info.guid, r.guid, 16);
        it.info.max_stack = r.max_stack;
        it.info.category = r.category;
        it.info.rarity = r.rarity;
        it.info.item_flags = r.item_flags;
        it.info.level_min = r.level_min;
        it.info.level_max = r.level_max;
        it.info.equip_slot = r.equip_slot;
        it.info.gear = r.gear;
        it.info.item_class = r.item_class;
        it.name.assign(r.name, r.name_len);
        named += r.name_len > 0;
        guid_ok += r.guid_id == r.id;
        items.push_back(std::move(it));
    }
    std::sort(items.begin(), items.end(), [](const Item& a, const Item& b) {
        return a.name != b.name ? a.name < b.name : a.info.id < b.info.id;
    });
    g_items = std::move(items);
    for (uint32_t i = 0; i < g_items.size(); ++i) {
        Item& it = g_items[i];
        it.info.name = KilnStr{it.name.data(), it.name.size()};
        g_by_id.emplace(it.info.id, i);
        if (!it.name.empty()) {
            g_by_name.emplace(it.name, i);
            g_by_lower.emplace(lower(it.name), i);
        }
    }
    g_catalog.store(true, std::memory_order_release);
    LOGI("catalog: %zu items from the item registry (%u with a debug name; GUID hash = item id for %u)", g_items.size(),
         named, guid_ok);
    if (guid_ok + 8 < g_items.size()) LOGW("catalog: %zu items whose id is not FNV-1a of their GUID", g_items.size() - guid_ok);
}

// ============================================================================================= tick ============

bool guarded_callback(KilnItemsDoneFn fn, const KilnItemsResult* r, void* user, unsigned long* code) {
    __try {
        fn(r, user);
        return true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool guarded_fuel_callback(KilnItemsFuelDoneFn fn, const KilnItemsFuelResult* r, void* user, unsigned long* code) {
    __try {
        fn(r, user);
        return true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool guarded_keep_callback(KilnItemsFuelKeepFn fn, uint64_t h, const KilnItemsFuelChange* c, uint32_t n, void* user,
                           unsigned long* code) {
    __try {
        fn(h, c, n, user);
        return true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void deliver_refills() {
    if (!g_queue_flags.has_refill_changes()) return;
    struct Out {
        KilnOwner owner;
        uint64_t handle;
        KilnItemsFuelKeepFn fn;
        void* user;
        std::vector<KilnItemsFuelChange> changes;
    };
    std::vector<Out> outs;
    {
        std::lock_guard lock(g_mu);
        for (Keep& k : g_keeps)
            if (k.on_refill && !k.changed.empty()) {
                outs.push_back(Out{k.owner, k.handle, k.on_refill, k.user, std::move(k.changed)});
                k.changed.clear();
            }
        sync_queue_flags_locked();
    }
    for (const Out& o : outs) {
        if (kiln::retire::gone(o.owner)) continue;
        unsigned long code = 0;
        if (!guarded_keep_callback(o.fn, o.handle, o.changes.data(), static_cast<uint32_t>(o.changes.size()), o.user, &code))
            LOGE("a refill callback (keep %llu) faulted (0x%08lx); ignored", static_cast<unsigned long long>(o.handle), code);
    }
}

void deliver_fuel() {
    deliver_refills();
    if (!g_queue_flags.has_fuel_done()) return;
    std::vector<KilnItemsFuelResult> done;
    std::vector<Callback> cbs;
    {
        std::lock_guard lock(g_mu);
        if (g_fuel_done.empty()) {
            sync_queue_flags_locked();
            return;
        }
        done.swap(g_fuel_done);
        sync_queue_flags_locked();
        for (const KilnItemsFuelResult& r : done) {
            auto it = g_callbacks.find(r.ticket);
            if (it == g_callbacks.end()) cbs.push_back(Callback{});
            else {
                cbs.push_back(it->second);
                g_callbacks.erase(it);
            }
        }
    }
    for (size_t i = 0; i < done.size(); ++i) {
        const KilnItemsFuelResult& r = done[i];
        LOGI("fuel ticket %llu%s: entity %u item 0x%08x flags 0x%x -> status %d, %u matched, %u changed, %u step(s)%s%s",
             static_cast<unsigned long long>(r.ticket), (r.flags & KILN_ITEMS_FUEL_DRY_RUN) ? " (dry run)" : "",
             r.entity, r.item, r.flags, r.status, r.matched, r.changed, r.steps, r.message[0] ? ": " : "", r.message);
        unsigned long code = 0;
        if (cbs[i].fuel_fn && callbacks::deliver(cbs[i]) && !guarded_fuel_callback(cbs[i].fuel_fn, &r, cbs[i].user, &code))
            LOGE("a Fuel result callback (owner %llu) faulted (0x%08lx); ignored",
                 static_cast<unsigned long long>(cbs[i].owner), code);
    }
}

bool guarded_move_callback(KilnItemsMoveDoneFn fn, const KilnItemsMoveResult* r, void* user, unsigned long* code) {
    __try {
        fn(r, user);
        return true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void deliver_moves() {
    if (!g_queue_flags.has_move_done()) return;
    std::vector<KilnItemsMoveResult> done;
    std::vector<Callback> cbs;
    {
        std::lock_guard lock(g_mu);
        if (g_move_done.empty()) {
            sync_queue_flags_locked();
            return;
        }
        done.swap(g_move_done);
        sync_queue_flags_locked();
        for (const KilnItemsMoveResult& r : done) {
            auto it = g_callbacks.find(r.ticket);
            if (it == g_callbacks.end()) cbs.push_back(Callback{});
            else {
                cbs.push_back(it->second);
                g_callbacks.erase(it);
            }
        }
    }
    for (size_t i = 0; i < done.size(); ++i) {
        const KilnItemsMoveResult& r = done[i];
        LOGI("move ticket %llu%s: kind %u, entity %u -> %u, status %d, done %u of %u, %u stack(s), %u change(s), %u step(s)%s%s",
             static_cast<unsigned long long>(r.ticket), (r.flags & KILN_ITEMS_MOVE_DRY_RUN) ? " (dry run)" : "", r.kind, r.from,
             r.to, r.status, r.done, r.requested, r.stacks, r.change_count, r.steps, r.message[0] ? ": " : "", r.message);
        unsigned long code = 0;
        if (cbs[i].move_fn && callbacks::deliver(cbs[i]) && !guarded_move_callback(cbs[i].move_fn, &r, cbs[i].user, &code))
            LOGE("a move result callback (owner %llu) faulted (0x%08lx); ignored",
                 static_cast<unsigned long long>(cbs[i].owner), code);
    }
}

void deliver() {
    deliver_fuel();
    deliver_moves();
    if (!g_queue_flags.has_done()) return;
    const std::vector<KilnItemsResult>* batch = nullptr;
    std::vector<Callback> cbs;
    {
        std::lock_guard lock(g_mu);
        if (g_done.empty() || g_done.delivering()) {
            sync_queue_flags_locked();
            return;
        }
        batch = &g_done.begin_delivery();
        sync_queue_flags_locked();
        const auto& done = *batch;
        cbs.reserve(done.size());
        for (const KilnItemsResult& r : done) {
            auto it = g_callbacks.find(r.ticket);
            if (it == g_callbacks.end()) cbs.push_back(Callback{nullptr, nullptr, 0});
            else {
                cbs.push_back(it->second);
                g_callbacks.erase(it);
            }
        }
    }
    const auto& done = *batch;
    for (size_t i = 0; i < done.size(); ++i) {
        const KilnItemsResult& r = done[i];
        LOGI("ticket %llu%s: item 0x%08x x%u, entity %u -> status %d, done %u, %u slot(s), %u step(s)%s%s",
             static_cast<unsigned long long>(r.ticket), (r.flags & KILN_ITEMS_DRY_RUN) ? " (dry run)" : "", r.item,
             r.requested, r.entity, r.status, r.done, r.change_count, r.steps, r.message[0] ? ": " : "", r.message);
        unsigned long code = 0;
        if (cbs[i].fn && callbacks::deliver(cbs[i]) && !guarded_callback(cbs[i].fn, &r, cbs[i].user, &code))
            LOGE("a result callback (owner %llu) faulted (0x%08lx); ignored", static_cast<unsigned long long>(cbs[i].owner),
                 code);
    }
    std::lock_guard lock(g_mu);
    g_done.end_delivery();
    sync_queue_flags_locked();
}

KilnItemsFuelResult fuel_failure(const FuelRequest& q, int32_t status, const char* why, uint64_t step) {
    KilnItemsFuelResult r{};
    r.size = sizeof r;
    r.ticket = q.ticket;
    r.entity = q.job.r.entity;
    r.item = q.job.r.item;
    r.flags = q.job.r.flags;
    r.steps = static_cast<uint32_t>(step - q.submitted);
    r.status = status;
    std::snprintf(r.message, sizeof r.message, "%s", why);
    return r;
}

KilnItemsMoveResult move_failure(const MoveRequest& q, int32_t status, const char* why, uint64_t step) {
    KilnItemsMoveResult r{};
    r.size = sizeof r;
    r.ticket = q.ticket;
    r.from = q.job.r.from;
    r.to = q.job.r.to;
    r.kind = q.job.r.kind;
    r.flags = q.job.r.flags;
    r.steps = static_cast<uint32_t>(step - q.submitted);
    r.status = status;
    std::snprintf(r.message, sizeof r.message, "%s", why);
    return r;
}

void expire() {
    if (!g_queue_flags.has_pending()) return;
    const int state = g_program.load(std::memory_order_relaxed);
    const uint64_t step = g_step.load(std::memory_order_relaxed), played = kiln::play_clock.ms();
    std::lock_guard lock(g_mu);
    while (!g_pending.empty()) {
        const Request& q = g_pending.front();
        const bool broken_now = state == KILN_ITEMS_PROGRAM_BROKEN || state == KILN_ITEMS_PROGRAM_NONE;
        const bool stale = played - q.at_ms > kTimeoutMs;
        if (!broken_now && !stale) break;
        KilnItemsResult r{};
        r.size = sizeof r;
        r.ticket = q.ticket;
        r.entity = q.job.r.entity;
        r.item = q.job.r.item;
        r.requested = q.job.r.count;
        r.flags = q.job.r.flags;
        r.steps = static_cast<uint32_t>(step - q.submitted);
        r.status = broken_now ? KILN_ITEMS_UNAVAILABLE : KILN_ITEMS_DROPPED;
        std::snprintf(r.message, sizeof r.message, "%s",
                      broken_now ? "give/take are off (see kiln.log)" : "the kiln_items program did not run for 10 s");
        g_done.push_back(r);
        g_pending.pop_front();
    }
    while (!g_move_pending.empty()) {
        const MoveRequest& q = g_move_pending.front();
        const bool broken_now = state == KILN_ITEMS_PROGRAM_BROKEN || state == KILN_ITEMS_PROGRAM_NONE;
        const bool stale = played - q.at_ms > kTimeoutMs;
        if (!broken_now && !stale) break;
        g_move_done.push_back(move_failure(q, broken_now ? KILN_ITEMS_UNAVAILABLE : KILN_ITEMS_DROPPED,
                                           broken_now ? "kiln.items' program is off (see kiln.log)"
                                                      : "the kiln_items program did not run for 10 s",
                                           step));
        g_move_pending.pop_front();
    }
    while (!g_fuel_pending.empty()) {
        const FuelRequest& q = g_fuel_pending.front();
        const bool broken_now = state == KILN_ITEMS_PROGRAM_BROKEN || state == KILN_ITEMS_PROGRAM_NONE;
        const bool stale = played - q.at_ms > kTimeoutMs;
        if (!broken_now && !stale) break;
        g_fuel_done.push_back(fuel_failure(q, broken_now ? KILN_ITEMS_UNAVAILABLE : KILN_ITEMS_DROPPED,
                                           broken_now ? "kiln.items' program is off (see kiln.log)"
                                                      : "the kiln_items program did not run for 10 s",
                                           step));
        g_fuel_pending.pop_front();
    }
    sync_queue_flags_locked();
}

void poll_world_program() {
    if (!g_world_api || g_program.load(std::memory_order_relaxed) != KILN_ITEMS_PROGRAM_PENDING) return;
    KilnProgramInfo pi{};
    pi.size = sizeof pi;
    if (g_world_api->program_info(g_world_program, &pi) != KILN_OK) return;
    if (pi.state == KILN_PROGRAM_ACTIVE) {
        g_program.store(KILN_ITEMS_PROGRAM_ACTIVE);
        set_detail("program registered (kiln.world), not run yet");
    } else if (pi.state == KILN_PROGRAM_REFUSED || pi.state == KILN_PROGRAM_FAULTED || pi.state == KILN_PROGRAM_SKIPPED) {
        g_program.store(KILN_ITEMS_PROGRAM_NONE);
        char b[160];
        std::snprintf(b, sizeof b, "kiln.world reports the program as state %u (see kiln.log)", pi.state);
        set_detail(b);
        LOGE("%s", b);
    }
}

// ---- world sessions ----
// The game closes the server world (a client leaving its hosted game). Requests queued for it end as dropped; the
// next server world's program run verifies its accessors and registry again (kiln.world, or the RegisterAllPrograms
// hook, registers kiln_items into each new server world).
void drop_moves_locked(uint64_t step) {
    while (!g_move_pending.empty()) {
        g_move_done.push_back(move_failure(g_move_pending.front(), KILN_ITEMS_DROPPED, "the server world closed", step));
        g_move_pending.pop_front();
    }
}

void drop_world(const char* why) {
    received_world_closed();  // 0.2.0-dev.32.11: rows of the closed world are not delivered
    {
        std::lock_guard lock(g_mu);
        const uint64_t step = g_step.load();
        while (!g_pending.empty()) {
            const Request& q = g_pending.front();
            KilnItemsResult r{};
            r.size = sizeof r;
            r.ticket = q.ticket;
            r.entity = q.job.r.entity;
            r.item = q.job.r.item;
            r.requested = q.job.r.count;
            r.flags = q.job.r.flags;
            r.steps = static_cast<uint32_t>(step - q.submitted);
            r.status = KILN_ITEMS_DROPPED;
            std::snprintf(r.message, sizeof r.message, "the server world closed");
            g_done.push_back(r);
            g_pending.pop_front();
        }
        while (!g_fuel_pending.empty()) {
            g_fuel_done.push_back(fuel_failure(g_fuel_pending.front(), KILN_ITEMS_DROPPED, "the server world closed", step));
            g_fuel_pending.pop_front();
        }
        drop_moves_locked(step);
        if (!g_keeps.empty()) LOGI("server world closed: %zu keep-full entr%s ended", g_keeps.size(), g_keeps.size() == 1 ? "y" : "ies");
        g_keeps.clear();
        g_keep_count.store(0);
        sync_queue_flags_locked();
    }
    g_verified = false;
    g_world.store(0);
    g_registry.store(nullptr);
    names_world_closed();
    instances_world_reset();  // v4: entity ids start again in the next world: every stamp is forgotten
    history_forget("the server world closed");  // 0.2.0-dev.32.12: and every move mark (take-unchanged)
    toolwear::world_reset();  // its queued records name entities of the world that went
    equip_world_closed();     // v5: waiting equips end as dropped
    gems_world_closed();      // gem wave G3: waiting forge actions end as dropped
    stations_world_closed();  // kiln.stations: waiting station actions end as dropped, watches restart
    upgrades::world_closed();
    containers::world_closed();  // placed containers' item filters named entities of the world that went
    basestock_server_closed();  // the crafting-stock overlay's entries named this world's templates and entities
    gear_world_closed();      // v8: waiting gear writes end as dropped
    kiln::gate_items_live::world_closed();  // the Gate's item binders (lane G8)
    rename_world_closed();    // v9: waiting renames end as dropped
    perks_world_reset();
    item_configs_world_reset();
    loot_game::world_reset();  // loot rules and asks named entities of the world that went
    deposit::world_reset();
    salvage::world_reset();
    scale_world_reset();      // v8 (P7): power and armour scales named entities of the world that went
    sets_world_closed();      // v6: every set snapshot named this world
    int expected = KILN_ITEMS_PROGRAM_RUNNING;
    if (g_program.compare_exchange_strong(expected, KILN_ITEMS_PROGRAM_ACTIVE))
        set_detail("program registered, not run yet in this world");
    LOGI("server world closed (%s): kiln_items waits for the next server world", why);
}

bool g_closed = false;  // tick thread

void KILN_CALL on_world(const KilnWorldEvent* ev, void*) {
    if (ev->kind != KILN_WORLD_SERVER) return;
    if (ev->event == KILN_WORLD_STOPPING) {
        storage_reset();
        fishing_world_stop();
        gather_world_stop();
        drop_world("the game is closing it");
        g_closed = true;
    } else if (ev->event == KILN_WORLD_STARTED) {
        if (ev->session > 1 && !g_closed) {
            storage_reset();
            fishing_world_stop();
            gather_world_stop();
            drop_world("a new server world started");
        }
        g_closed = false;
    }
}

void KILN_CALL on_pre(const KilnTickInfo* tick, void*) {
    g_step.store(tick->step, std::memory_order_relaxed);
    kiln::play_clock.tick();  // the limits meant in seconds, in every module of this DLL
    {
        float dt = tick->clock_delta > 0 && tick->clock_delta < 60 ? tick->clock_delta / 60.0f : 0.0f;  // the 60 Hz clock
        uint32_t bits;
        std::memcpy(&bits, &dt, 4);
        g_step_dt_bits.store(bits, std::memory_order_relaxed);
    }
    const uintptr_t sw = g_world.load(std::memory_order_relaxed);
    const uintptr_t server_world = sw ? sw : g_api->server_world();
    storage_pre(tick->step);
    xfer_set_step(tick->step);
    containers::set_step(tick->step);
    upgrades::set_step(tick->step);
    received_set_step(tick->step);
    {
        const uint64_t epoch = instances_epoch();
        instances_pre(server_world, tick->step);  // v4: the id counter check, prune
        // take-unchanged: the id counter went down (the stamps were forgotten): ids name other items now
        if (instances_epoch() != epoch) history_forget("the entity id counter went down");
        if (instances_epoch() != epoch) gather_world_stop();  // the marks name loose items by id
    }
    poll_world_program();
    if (E.wear_ok) {
        toolwear::tick();
        if (server_world) {  // dev.28: the debit's two programs, using the cached kiln.world table
            if (const void* ws = g_world_service.load(std::memory_order_acquire))
                toolwear::verify_programs(ws);
        }
    }
    expire();
    deliver();
    received_deliver();  // 0.2.0-dev.32.11: the rows of the last step's commits, after kiln.items' own results
    sets_pre(tick->step);  // v6: snapshot expiry and stamp resets, before equip_pre hands requests to the program
    equip_pre(server_world, tick->step);  // v5
    gems_pre(tick->step);  // gem wave G3: forge actions' layout check, results, held players' actions
    basestock_server_pre();    // 0.2.0-dev.32.3: the crafting-stock overlay's entries, its hooks on demand, its cache
    fishing_pre();             // 1.0 (kiln#331): dispatch held FishCaughtEvent catches and cap row updates
    gather_pre();              // 1.0 (kiln#496): kiln.gather's cap row
    stations_pre(tick->step);  // kiln.stations: unlock checks, results, the watch
    gear_pre(tick->step);      // v8: the gear program's state, timeouts, results
    costs::pre(tick->step);    // kiln.item_costs (0.2.0-dev.32): what did not run, expiry, the receipts' log lines
    rename_pre(tick->step);    // v9: container renames through the game's rename, results
    perks_pre();
    item_configs_pre();
    scale_pre();               // v8 (P7): the stamps were forgotten (the id counter went down): so are the scales
    xfer_deliver();
    selftest_pre(tick->step);
    if (!g_catalog.load(std::memory_order_relaxed) && (tick->step & 7) == 0) build_catalog();
}

// ============================================================================================= table ===========

KilnResult submit(bool take, KilnOwner owner, const KilnItemsRequest* r, KilnItemsDoneFn done, void* user,
                  uint64_t* out_ticket, bool* caller_pending) {
    if (!r || r->size < sizeof(KilnItemsRequest) || r->entity == 0 || r->item == 0 || r->count == 0 ||
        r->count > kMaxCount)
        return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t allowed = take ? (KILN_ITEMS_EXACT_SLOT | KILN_ITEMS_DRY_RUN | KILN_ITEMS_TAKE_CHECKED |
                                     KILN_ITEMS_TAKE_UNMOVED)
                                  : (KILN_ITEMS_LEVEL | KILN_ITEMS_RARITY | KILN_ITEMS_ALL_OR_NOTHING |
                                     KILN_ITEMS_NOTIFY | KILN_ITEMS_NO_MERGE | KILN_ITEMS_DRY_RUN | KILN_ITEMS_RECIPE |
                                     KILN_ITEMS_UNLOCK | KILN_ITEMS_GEM_SLOT | KILN_ITEMS_GEM_SLOT_ANY |
                                     KILN_ITEMS_REPLACE | KILN_ITEMS_DYE | KILN_ITEMS_DURABILITY |
                                     KILN_ITEMS_REPLACE_LINKED | KILN_ITEMS_REPLACE_STACK);
    if (r->flags & ~allowed) return KILN_ERR_INVALID_ARGUMENT;
    // gear options at creation (pide.cpp): not with a recipe; `unlock` only with UNLOCK (1..5, 255 = all)
    if (!pide_request_valid(r->flags, r->unlock)) return KILN_ERR_INVALID_ARGUMENT;
    // v7: DYE and DURABILITY read the Ex request; REPLACE names the one item entity it re-creates. 0.2.0-dev.32.11:
    // REPLACE_LINKED is always the KilnItemsReplaceRequest (an Ex request, then the old item and its stamp)
    // 1.0 (GitHub #416): REPLACE_STACK is always the KilnItemsStackReplaceRequest (an Ex request, then the stack's item and
    // whole count)
    const bool linked = (r->flags & KILN_ITEMS_REPLACE_LINKED) != 0;
    const bool stacked = (r->flags & KILN_ITEMS_REPLACE_STACK) != 0;
    const bool ex = linked || stacked || (r->flags & (KILN_ITEMS_DYE | KILN_ITEMS_DURABILITY)) != 0;
    const auto* rx = reinterpret_cast<const KilnItemsRequestEx*>(r);
    if (ex && (r->size < sizeof(KilnItemsRequestEx) || rx->reserved[0] || rx->reserved[1])) return KILN_ERR_INVALID_ARGUMENT;
    const auto* rr = reinterpret_cast<const KilnItemsReplaceRequest*>(r);
    if (linked && !replace_linked_request_valid(r)) return KILN_ERR_INVALID_ARGUMENT;
    if (linked && !instances_on()) return KILN_ERR_UNAVAILABLE;  // the stamps are what the old item is checked against
    if (stacked && !replace_stack_request_valid(r)) return KILN_ERR_INVALID_ARGUMENT;
    if ((r->flags & KILN_ITEMS_DURABILITY) && !(rx->durability >= 0.0f && rx->durability <= 1.0f)) return KILN_ERR_INVALID_ARGUMENT;
    if ((r->flags & KILN_ITEMS_REPLACE) &&
        (r->count != 1 || !r->slot || !r->pide || (r->flags & (KILN_ITEMS_RECIPE | KILN_ITEMS_NO_MERGE))))
        return KILN_ERR_INVALID_ARGUMENT;
    if ((r->flags & (KILN_ITEMS_UNLOCK | KILN_ITEMS_GEM_SLOT)) && !pide_available()) return KILN_ERR_UNAVAILABLE;
    if ((r->flags & (KILN_ITEMS_GEM_SLOT_ANY | KILN_ITEMS_DYE | KILN_ITEMS_DURABILITY)) && !pide_sockets_available())
        return KILN_ERR_UNAVAILABLE;
    if ((r->flags & KILN_ITEMS_RECIPE) && ((r->flags & (KILN_ITEMS_LEVEL | KILN_ITEMS_RARITY)) || r->slot))
        return KILN_ERR_INVALID_ARGUMENT;
    if ((r->flags & KILN_ITEMS_RARITY) && r->rarity > 4) return KILN_ERR_INVALID_ARGUMENT;
    if ((r->flags & KILN_ITEMS_LEVEL) && (r->level == 0 || r->level > 255)) return KILN_ERR_INVALID_ARGUMENT;
    if (r->slot && ((r->slot >> 40) != 0 || KILN_SLOT_INDEX(r->slot) > 7 || KILN_SLOT_INVENTORY(r->slot) == 0))
        return KILN_ERR_INVALID_ARGUMENT;
    if ((r->flags & KILN_ITEMS_EXACT_SLOT) && !r->slot) return KILN_ERR_INVALID_ARGUMENT;
    // checked-take (0.2.0-dev.32.11): exact slot only; a KilnItemsCheckedTakeRequest may name the item entity's stamp
    const bool checked = take && (r->flags & KILN_ITEMS_TAKE_CHECKED) != 0;
    if (take && (r->flags & KILN_ITEMS_TAKE_UNMOVED) && !checked) return KILN_ERR_INVALID_ARGUMENT;
    // A larger request must not silently downgrade to an unchecked take just because both checked flags were omitted.
    if (take && !(r->flags & KILN_ITEMS_TAKE_UNMOVED) && r->size >= sizeof(KilnItemsUnmovedTakeRequest) &&
        reinterpret_cast<const KilnItemsUnmovedTakeRequest*>(r)->mark != 0)
        return KILN_ERR_INVALID_ARGUMENT;
    uint32_t take_stamp = 0;
    uint64_t take_mark = 0;  // take-unchanged (0.2.0-dev.32.12): the move mark the item entity must still have
    if (checked) {
        if (!checked_take_request_valid(r)) return KILN_ERR_INVALID_ARGUMENT;
        if (r->size >= sizeof(KilnItemsCheckedTakeRequest))
            take_stamp = reinterpret_cast<const KilnItemsCheckedTakeRequest*>(r)->stamp;
        if (r->flags & KILN_ITEMS_TAKE_UNMOVED) take_mark = reinterpret_cast<const KilnItemsUnmovedTakeRequest*>(r)->mark;
        if (take_stamp && !instances_on()) return KILN_ERR_UNAVAILABLE;  // the stamps are what the item is checked against
        if (take_mark && history_check(r->pide, take_mark) == 2) return KILN_ERR_UNAVAILABLE;  // no history to check against
    }
    if (!E.tx_ok || !E.op_layout_ok || !g_tx) return KILN_ERR_UNAVAILABLE;  // every job here reads its op list
    const int state = g_program.load();
    if (state == KILN_ITEMS_PROGRAM_NONE || state == KILN_ITEMS_PROGRAM_BROKEN) return KILN_ERR_UNAVAILABLE;
    Request q{};
    q.ticket = g_next_ticket.fetch_add(1);
    q.owner = owner;
    q.job.take = take;
    q.job.r = *r;
    q.job.r.size = sizeof(KilnItemsRequest);
    if (ex) {
        q.job.dye = rx->dye;
        q.job.durability = rx->durability;
    }
    if (linked) {
        q.job.old_item = rr->old_item;
        q.job.old_stamp = rr->old_stamp;
        q.job.old_socket = rr->old_socket;
    }
    if (stacked) {
        const auto* rs = reinterpret_cast<const KilnItemsStackReplaceRequest*>(r);
        q.job.old_item = rs->old_item;
        q.job.old_count = rs->old_count;
    }
    if (checked) {
        q.job.old_stamp = take_stamp;
        q.job.mark = take_mark;
    }
    q.submitted = g_step.load();
    q.at_ms = kiln::play_clock.ms();
    {
        std::lock_guard lock(g_mu);
        if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
        if (g_pending.size() >= kMaxPending) return KILN_ERR_UNAVAILABLE;
        g_pending.push_back(q);
        if (done) g_callbacks.emplace(q.ticket, Callback{done, user, owner, caller_pending});
        sync_queue_flags_locked();
    }
    if (out_ticket) *out_ticket = q.ticket;
    return KILN_OK;
}

// The old API front-ends tell the Gate what a call did once it finished (gate_items_front.h; lane G8)
KilnResult KILN_CALL t_give(KilnOwner owner, const KilnItemsRequest* r, KilnItemsDoneFn done, void* user,
                            uint64_t* out) {
    return kiln::gate_items_front::give(false, owner, r, done, user, out, &submit);
}
KilnResult KILN_CALL t_take(KilnOwner owner, const KilnItemsRequest* r, KilnItemsDoneFn done, void* user,
                            uint64_t* out) {
    return kiln::gate_items_front::give(true, owner, r, done, user, out, &submit);
}

bool fuel_flags_ok(uint32_t f, bool keep) {
    const uint32_t mode = f & (KILN_ITEMS_FUEL_FILL | KILN_ITEMS_FUEL_ADD);
    if (f & ~(KILN_ITEMS_FUEL_FILL | KILN_ITEMS_FUEL_ADD | KILN_ITEMS_FUEL_INVENTORIES | KILN_ITEMS_FUEL_DRY_RUN))
        return false;
    if (mode == (KILN_ITEMS_FUEL_FILL | KILN_ITEMS_FUEL_ADD)) return false;
    if (keep && (mode == 0 || (f & KILN_ITEMS_FUEL_DRY_RUN))) return false;  // a keep fills or adds
    return true;
}

bool fuel_usable() {
    const int state = g_program.load();
    return E.fuel_ok && state != KILN_ITEMS_PROGRAM_NONE && state != KILN_ITEMS_PROGRAM_BROKEN;
}

KilnResult fuel_submit(KilnOwner owner, const KilnItemsFuelRequest* r, KilnItemsFuelDoneFn done, void* user,
                       uint64_t* out_ticket, bool* caller_pending) {
    if (!r || r->size < sizeof(KilnItemsFuelRequest) || r->entity == 0 || r->limit < 0 ||
        !fuel_flags_ok(r->flags, false))
        return KILN_ERR_INVALID_ARGUMENT;
    if (!fuel_usable()) return KILN_ERR_UNAVAILABLE;
    FuelRequest q{};
    q.ticket = g_next_ticket.fetch_add(1);
    q.owner = owner;
    q.job.r = *r;
    q.job.r.size = sizeof(KilnItemsFuelRequest);
    q.submitted = g_step.load();
    q.at_ms = kiln::play_clock.ms();
    {
        std::lock_guard lock(g_mu);
        if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
        if (g_fuel_pending.size() >= kMaxPending) return KILN_ERR_UNAVAILABLE;
        g_fuel_pending.push_back(q);
        if (done) {
            Callback cb{};
            cb.user = user;
            cb.owner = owner;
            cb.caller_pending = caller_pending;
            cb.fuel_fn = done;
            g_callbacks.emplace(q.ticket, cb);
        }
        sync_queue_flags_locked();
    }
    if (out_ticket) *out_ticket = q.ticket;
    return KILN_OK;
}

KilnResult KILN_CALL t_fuel(KilnOwner owner, const KilnItemsFuelRequest* r, KilnItemsFuelDoneFn done, void* user,
                            uint64_t* out_ticket) {
    return kiln::gate_items_front::fuel(owner, r, done, user, out_ticket, &fuel_submit);
}

KilnResult KILN_CALL t_fuel_read(KilnEntity entity, int32_t* current, int32_t* max) {
    if (entity == 0) return KILN_ERR_INVALID_ARGUMENT;
    if (!E.fuel_ok || !E.read_ok) return KILN_ERR_UNAVAILABLE;
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    const uintptr_t world = g_world.load();
    if (!world) return KILN_ERR_UNAVAILABLE;
    void* attributes = reinterpret_cast<void*>(g_api->singleton(world, KilnStr{"impact::AttributeRegistry", 25}));
    if (!attributes) return KILN_ERR_UNAVAILABLE;
    int32_t cur = 0, mx = 0;
    bool found = false;
    unsigned long code = 0;
    if (!read_fuel(world, attributes, entity, &cur, &mx, &found, &code)) {
        LOGE("reading entity %u's Fuel faulted (0x%08lx)", entity, code);
        return KILN_ERR_INTERNAL;
    }
    if (!found) return KILN_ERR_NOT_FOUND;
    if (current) *current = cur;
    if (max) *max = mx;
    return KILN_OK;
}

KilnResult KILN_CALL t_fuel_keep(KilnOwner owner, const KilnItemsFuelRequest* r, KilnItemsFuelKeepFn on_refill,
                                 void* user, uint64_t* out_handle) {
    if (!r || !out_handle || r->size < sizeof(KilnItemsFuelRequest) || r->entity == 0 || r->limit < 0 ||
        !fuel_flags_ok(r->flags, true) || ((r->flags & KILN_ITEMS_FUEL_ADD) && r->units <= 0))
        return KILN_ERR_INVALID_ARGUMENT;
    if (!fuel_usable()) return KILN_ERR_UNAVAILABLE;
    Keep k{};
    k.handle = g_next_ticket.fetch_add(1);
    k.owner = owner;
    k.job.r = *r;
    k.job.r.size = sizeof(KilnItemsFuelRequest);
    k.on_refill = on_refill;
    k.user = user;
    k.rate = (r->flags & KILN_ITEMS_FUEL_ADD) ? r->units : 0.0;
    {
        std::lock_guard lock(g_mu);
        if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
        if (g_keeps.size() >= kMaxKeeps) return KILN_ERR_UNAVAILABLE;
        g_keeps.push_back(k);
        g_keep_count.store(static_cast<uint32_t>(g_keeps.size()));
        sync_queue_flags_locked();
    }
    *out_handle = k.handle;
    LOGI("refill %llu: entity %u%s item 0x%08x, %s%s (owner %llu)", static_cast<unsigned long long>(k.handle), r->entity,
         (r->flags & KILN_ITEMS_FUEL_INVENTORIES) ? " (its inventories)" : "", r->item,
         (r->flags & KILN_ITEMS_FUEL_ADD) ? "units per second " : "keep full",
         (r->flags & KILN_ITEMS_FUEL_ADD) ? std::to_string(r->units).c_str() : "",
         static_cast<unsigned long long>(owner));
    return KILN_OK;
}

KilnResult KILN_CALL t_fuel_keep_end(uint64_t handle) {
    std::lock_guard lock(g_mu);
    for (auto it = g_keeps.begin(); it != g_keeps.end(); ++it) {
        if (it->handle != handle) continue;
        g_keeps.erase(it);
        g_keep_count.store(static_cast<uint32_t>(g_keeps.size()));
        sync_queue_flags_locked();
        LOGI("refill %llu ended", static_cast<unsigned long long>(handle));
        return KILN_OK;
    }
    return KILN_ERR_NOT_FOUND;
}

KilnResult move_submit(KilnOwner owner, const KilnItemsMoveRequest* r, KilnItemsMoveDoneFn done, void* user,
                       uint64_t* out_ticket, bool* caller_pending) {
    constexpr uint32_t kAllowed = KILN_ITEMS_MOVE_DRY_RUN | KILN_ITEMS_MOVE_EQUIPPED | KILN_ITEMS_MOVE_ACTIONBAR |
                                  KILN_ITEMS_MOVE_SILENT | KILN_ITEMS_MOVE_CHECKED | KILN_ITEMS_MOVE_AS_PICKUP | KILN_ITEMS_MOVE_CHEST;
    if (!r || r->size < sizeof(KilnItemsMoveRequest) || r->from == 0 || r->to == 0 || r->from == r->to ||
        r->kind > KILN_MOVE_ALL || (r->flags & ~kAllowed))
        return KILN_ERR_INVALID_ARGUMENT;
    if (r->kind == KILN_MOVE_STACK) {
        if (r->slot == 0 || (r->slot >> 40) != 0 || KILN_SLOT_INDEX(r->slot) > 7 || KILN_SLOT_INVENTORY(r->slot) == 0 ||
            r->count > kMaxCount)
            return KILN_ERR_INVALID_ARGUMENT;
        if (r->to_slot && ((r->to_slot >> 40) != 0 || KILN_SLOT_INDEX(r->to_slot) > 7 || KILN_SLOT_INVENTORY(r->to_slot) == 0))
            return KILN_ERR_INVALID_ARGUMENT;
    } else if (r->slot != 0 || r->to_slot != 0 || r->count != 0) {
        return KILN_ERR_INVALID_ARGUMENT;
    }
    if (r->kind != KILN_MOVE_STACK && (r->flags & KILN_ITEMS_MOVE_EQUIPPED)) return KILN_ERR_INVALID_ARGUMENT;
    if (!E.move_ok || !E.tx_ok || !g_tx) return KILN_ERR_UNAVAILABLE;
    if ((r->flags & KILN_ITEMS_MOVE_AS_PICKUP) && !E.pickup_move_ok) return KILN_ERR_UNAVAILABLE;  // items.move.pickup off
    const int state = g_program.load();
    if (state == KILN_ITEMS_PROGRAM_NONE || state == KILN_ITEMS_PROGRAM_BROKEN) return KILN_ERR_UNAVAILABLE;
    MoveRequest q{};
    q.ticket = g_next_ticket.fetch_add(1);
    q.owner = owner;
    if (r->flags & KILN_ITEMS_MOVE_CHEST) {
        if (r->flags != (KILN_ITEMS_MOVE_CHECKED | KILN_ITEMS_MOVE_CHEST) || r->size < sizeof(KilnItemsChestMoveRequest) ||
            r->kind != KILN_MOVE_STACK || r->count != 1 || !r->to_slot)
            return KILN_ERR_INVALID_ARGUMENT;
        const auto& request = *reinterpret_cast<const KilnItemsChestMoveRequest*>(r);
        const auto& c = request.chest;
        if (!c.player || c.player > kMaxPlayer || !c.handle || (c.player != r->from && c.player != r->to) ||
            (c.player == r->from ? r->to : r->from) <= kMaxPlayer ||
            (c.chest_serial >> 60) != 4 || !static_cast<uint32_t>(c.chest_serial) ||
            (request.checked.source.pide && request.checked.source.count != 1))
            return KILN_ERR_INVALID_ARGUMENT;
        q.job.chest = c;
        if (!E.commit_guards_ok) return KILN_ERR_UNAVAILABLE;
    }
    if (r->flags & KILN_ITEMS_MOVE_CHECKED) {
        if (r->kind != KILN_MOVE_STACK || r->size < sizeof(KilnItemsCheckedMoveRequest))
            return KILN_ERR_INVALID_ARGUMENT;
        const auto& checked = *reinterpret_cast<const KilnItemsCheckedMoveRequest*>(r);
        auto valid = [](const KilnItemsSlotWitness& w) {
            return w.item && w.count && ((w.pide == 0) == (w.stamp == 0)) && w.pide != 0xffffffffu;
        };
        if (!valid(checked.source)) return KILN_ERR_INVALID_ARGUMENT;
        const auto& d = checked.destination;
        if (d.item || d.count || d.pide || d.stamp) {
            if (!r->to_slot || !valid(d)) return KILN_ERR_INVALID_ARGUMENT;
        }
        q.job.source = checked.source;
        q.job.destination = checked.destination;
    }
    q.job.r = *r;
    q.job.r.size = sizeof(KilnItemsMoveRequest);
    q.submitted = g_step.load();
    q.at_ms = kiln::play_clock.ms();
    {
        std::lock_guard lock(g_mu);
        if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
        if (g_move_pending.size() >= kMaxPending) return KILN_ERR_UNAVAILABLE;
        g_move_pending.push_back(q);
        if (done) {
            Callback cb{};
            cb.user = user;
            cb.owner = owner;
            cb.caller_pending = caller_pending;
            cb.move_fn = done;
            g_callbacks.emplace(q.ticket, cb);
        }
        sync_queue_flags_locked();
    }
    if (out_ticket) *out_ticket = q.ticket;
    return KILN_OK;
}

// A move within one owner (KILN_ITEMS_MOVE_WITHIN, since 0.2.0-dev.32.11): its own check (slotmove_logic.h request_ok:
// CHECKED with both witnesses, `to` == `from`, a destination slot), then the same queue as every move; the program runs it
// as run_move_within_impl (engine.cpp). move_submit keeps refusing `to` == `from` for every other move.
KilnResult move_within_submit(KilnOwner owner, const KilnItemsMoveRequest* r, KilnItemsMoveDoneFn done, void* user,
                              uint64_t* out_ticket, bool* caller_pending) {
    if (!r || r->size < sizeof(KilnItemsCheckedMoveRequest)) return KILN_ERR_INVALID_ARGUMENT;
    const auto& checked = *reinterpret_cast<const KilnItemsCheckedMoveRequest*>(r);
    if (!within::request_ok(checked, kMaxCount)) return KILN_ERR_INVALID_ARGUMENT;
    if (!E.move_ok || !E.tx_ok || !g_tx) return KILN_ERR_UNAVAILABLE;
    const int state = g_program.load();
    if (state == KILN_ITEMS_PROGRAM_NONE || state == KILN_ITEMS_PROGRAM_BROKEN) return KILN_ERR_UNAVAILABLE;
    MoveRequest q{};
    q.ticket = g_next_ticket.fetch_add(1);
    q.owner = owner;
    q.job.r = *r;
    q.job.r.size = sizeof(KilnItemsMoveRequest);
    q.job.source = checked.source;
    q.job.destination = checked.destination;
    q.submitted = g_step.load();
    q.at_ms = kiln::play_clock.ms();
    {
        std::lock_guard lock(g_mu);
        if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
        if (g_move_pending.size() >= kMaxPending) return KILN_ERR_UNAVAILABLE;
        g_move_pending.push_back(q);
        if (done) {
            Callback cb{};
            cb.user = user;
            cb.owner = owner;
            cb.caller_pending = caller_pending;
            cb.move_fn = done;
            g_callbacks.emplace(q.ticket, cb);
        }
        sync_queue_flags_locked();
    }
    if (out_ticket) *out_ticket = q.ticket;
    return KILN_OK;
}

KilnResult KILN_CALL t_move(KilnOwner owner, const KilnItemsMoveRequest* r, KilnItemsMoveDoneFn done, void* user,
                            uint64_t* out_ticket) {
    if (r && r->size >= sizeof(KilnItemsMoveRequest) && (r->flags & KILN_ITEMS_MOVE_WITHIN))
        return kiln::gate_items_front::move(owner, r, done, user, out_ticket, &move_within_submit);
    return kiln::gate_items_front::move(owner, r, done, user, out_ticket, &move_submit);
}

KilnResult KILN_CALL t_container_name(KilnEntity entity, char* buf, uint32_t capacity, uint32_t* out_len) {
    if (out_len) *out_len = 0;
    if (entity == 0 || (capacity && !buf)) return KILN_ERR_INVALID_ARGUMENT;
    if (!E.names_ok || !E.read_ok) return KILN_ERR_UNAVAILABLE;
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    const uintptr_t world = g_api->server_world();
    if (!world) return KILN_ERR_UNAVAILABLE;
    return name_of(world, entity, buf, capacity, out_len);
}

KilnResult KILN_CALL t_transfer_rule(KilnOwner owner, const KilnItemsTransferRule* r, uint64_t* out) {
    return xfer_add_rule(owner, r, out);
}
KilnResult KILN_CALL t_transfer_listen(KilnOwner owner, KilnItemsTransferFn fn, void* user, uint64_t* out) {
    return xfer_add_handler(owner, fn, user, out);
}
KilnResult KILN_CALL t_transfer_report(KilnOwner owner, KilnItemsTransferReportFn fn, void* user, uint64_t* out) {
    return xfer_add_reporter(owner, fn, user, out);
}
KilnResult KILN_CALL t_transfer_end(uint64_t handle) { return xfer_end(handle); }

KilnResult KILN_CALL t_status2(KilnItemsStatus2* out) {
    if (!out || out->size < sizeof(KilnItemsStatus2)) return KILN_ERR_INVALID_ARGUMENT;
    std::memset(out, 0, sizeof *out);
    out->size = sizeof *out;
    out->moves = E.move_ok && g_program.load() == KILN_ITEMS_PROGRAM_RUNNING;
    out->names = E.names_ok && E.read_ok;
    out->reserved |= KILN_ITEMS_HAS_MOVE_WITHIN;  // moves within one owner (0.2.0-dev.32.11); xfer_status ORs its own bits
    xfer_status(out);
    out->reserved |= KILN_ITEMS_HAS_CHECKED_MOVE;  // xfer_status may have set KILN_ITEMS_HAS_SORT_KEEP
    if (E.commit_guards_ok) out->reserved |= KILN_ITEMS_HAS_CHEST_MOVE;
    if (E.move_ok && E.pickup_move_ok) out->reserved |= KILN_ITEMS_HAS_PICKUP_MOVE;  // 0.2.0-dev.32.11
    if (instances_on()) out->reserved |= KILN_ITEMS_HAS_REPLACE_LINKED;  // 0.2.0-dev.32.11: give takes the declared replacement
    out->reserved |= KILN_ITEMS_HAS_CHECKED_TAKE;  // 0.2.0-dev.32.11: take takes KILN_ITEMS_TAKE_CHECKED (gear needs the gem accessor)
    if (history_available()) out->reserved |= KILN_ITEMS_HAS_MOVE_MARKS;  // 0.2.0-dev.32.12: read_marked, KILN_ITEMS_TAKE_UNMOVED
    if (E.equip_in_place_ok) out->reserved |= KILN_ITEMS_HAS_EQUIP_IN_PLACE;  // #186: KILN_ITEMS_EQUIP_IN_PLACE
    out->reserved |= KILN_ITEMS_HAS_REPLACE_STACK;  // 1.0 (#416): KILN_ITEMS_REPLACE_STACK, a give's own calls only
    out->moves_done = g_moves_done.load();
    out->names_found = names_found();
    if (!out->detail[0]) {
        const char* why = !E.move_ok ? "items.move is off on this build" : !E.names_ok ? "items.names is off on this build"
                          : !E.transfer_ok ? "items.transfer is off on this build" : "";
        std::snprintf(out->detail, sizeof out->detail, "%s", why);
    }
    return KILN_OK;
}

KilnResult KILN_CALL t_cancel(uint64_t ticket) {
    if (deposit::cancel_ticket(ticket)) return KILN_OK;
    if (equip_cancel(ticket)) return KILN_OK;
    if (gear_cancel(ticket)) return KILN_OK;  // v8
    if (rename_cancel(ticket)) return KILN_OK;  // v9
    std::lock_guard lock(g_mu);
    return callbacks::cancel(g_callbacks, ticket) ? KILN_OK : KILN_ERR_NOT_FOUND;
}

void cancel_owner(KilnOwner owner, bool drain) {
    received_cancel_owner(owner, drain);
    {
        std::lock_guard lock(g_mu);
        callbacks::cancel_owner(g_callbacks, owner);
        const size_t before = g_keeps.size();
        g_keeps.erase(std::remove_if(g_keeps.begin(), g_keeps.end(), [owner](const Keep& k) { return k.owner == owner; }),
                      g_keeps.end());
        g_keep_count.store(static_cast<uint32_t>(g_keeps.size()));
        sync_queue_flags_locked();
        if (before != g_keeps.size()) LOGI("owner %llu: %zu keep-full entr%s ended", static_cast<unsigned long long>(owner),
                                           before - g_keeps.size(), before - g_keeps.size() == 1 ? "y" : "ies");
    }
    equip_cancel_owner(owner);
    sets_cancel_owner(owner);  // v6: the owner's snapshots
    pide_socket_roll(owner, nullptr);  // v7: the owner's socket rolls
    gear_cancel_owner(owner);          // v8: the owner's gear write callbacks
    rename_cancel_owner(owner);        // v9: the owner's rename callbacks
    pide_rarity_rolls(owner, nullptr, 0, 0);  // v8 (P5): the owner's rarity rolls
    // Draining a running transfer callback must not hold the request mutex: that callback may queue a request.
    xfer_end_owner(owner, drain);
    loot_game::end_owner(owner);
    deposit::end_owner(owner);
    salvage::end_owner(owner);
    craft_sources_cancel_owner(owner);
    if (drain) storage_cancel_owner(owner);  // storage has its own observer
    fishing_cancel_owner(owner);
    gather_cancel_owner(owner);
    gems_cancel_owner(owner);
}

void KILN_CALL t_cancel_owner(KilnOwner owner) { cancel_owner(owner, true); }

void KILN_CALL owner_retiring(KilnOwner owner, void*) {
    kiln::retire::mark(owner);
    cancel_owner(owner, false);  // close even without another tick, never wait for a callback
}

KilnResult KILN_CALL t_read(KilnEntity entity, KilnItemsInventory* info, KilnItemsSlot* slots, uint32_t capacity,
                            uint32_t* out_count) {
    if (out_count) *out_count = 0;
    if (entity == 0 || (capacity && !slots) || (info && info->size < sizeof(KilnItemsInventory)))
        return KILN_ERR_INVALID_ARGUMENT;
    if (!E.read_ok) return KILN_ERR_UNAVAILABLE;
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    const uintptr_t world = g_world.load();
    if (!world) return KILN_ERR_UNAVAILABLE;
    ReadOut ro{};
    ro.info.size = sizeof ro.info;
    // The walk can discover a missing or foreign page after filling a valid prefix. Keep that prefix
    // private until the whole tree passes, including for read_marked and short buffers.
    KilnItemsSlot staged[KILN_ITEMS_MAX_INVENTORIES * kSlotsPerPage];
    ro.slots = staged;
    ro.capacity = std::min<uint32_t>(capacity, std::size(staged));
    unsigned long code = 0;
    if (!read_inventory(world, g_registry.load(), entity, &ro, &code)) {
        LOGE("reading entity %u's inventory faulted (0x%08lx)", entity, code);
        return KILN_ERR_INTERNAL;
    }
    if (ro.incomplete) return KILN_ERR_UNAVAILABLE; // no partial result or move marks, even with a small buffer
    if (!ro.found) return KILN_ERR_NOT_FOUND;
    // Private pages belong only to their storage holder, even when reached through a Virtual link.
    for (uint32_t i = 0; i < ro.info.inventory_count; ++i) {
        const auto page = ro.info.inventories[i];
        if (storage_contains(page) && storage_root(page) != entity) return KILN_ERR_UNAVAILABLE;
    }
    if (ro.written) std::memcpy(slots, staged, ro.written * sizeof *slots);
    if (info) *info = ro.info;
    if (out_count) *out_count = ro.written;
    return ro.written < ro.info.slot_total ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}

// 0.2.0-dev.32.12 (take-unchanged): read() with each slot's move mark (history.h). The history starts here, on the tick
// thread where no world job runs; the sequence is taken before the slots are read, so a move during the read can only make
// a mark stale (history.h MoveHistory::mark_seen), never fresh.
KilnResult KILN_CALL t_read_marked(KilnEntity entity, KilnItemsInventory* info, KilnItemsSlot* slots, uint64_t* marks,
                                   uint32_t capacity, uint32_t* out_count) {
    if (out_count) *out_count = 0;
    if (capacity && !marks) return KILN_ERR_INVALID_ARGUMENT;
    for (uint32_t i = 0; i < capacity; ++i) marks[i] = 0;
    // the start needs read()'s own preconditions: the tick thread and a server world (read() answers the rest)
    const bool can = E.read_ok && g_api->on_tick_thread() && g_world.load() && entity != 0;
    const uint64_t snapshot = can ? history_read_begin() : 0;
    uint32_t n = 0;
    const KilnResult rc = t_read(entity, info, slots, capacity, &n);
    if (out_count) *out_count = n;
    if (rc == KILN_OK || rc == KILN_ERR_BUFFER_TOO_SMALL) history_read_marks(slots, n < capacity ? n : capacity, snapshot, marks);
    return rc;
}

KilnResult KILN_CALL t_find(uint32_t flags, KilnEntity* out, uint32_t capacity, uint32_t* out_count) {
    if (out_count) *out_count = 0;
    if ((capacity && !out) || (flags & ~0x1Fu)) return KILN_ERR_INVALID_ARGUMENT;
    if (!E.read_ok) return KILN_ERR_UNAVAILABLE;
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    const uintptr_t world = g_world.load();
    if (!world) return KILN_ERR_UNAVAILABLE;
    unsigned long code = 0;
    uint32_t total = 0;
    if (g_world_api && g_world_api->header.size >= offsetof(KilnWorldApi, find) + sizeof(void*)) {
        std::vector<KilnEntity> all(1u << 16);
        uint32_t n = 0;
        KilnResult rc = g_world_api->find(kHashInventorySetup, all.data(), static_cast<uint32_t>(all.size()), &n);
        if (rc == KILN_ERR_BUFFER_TOO_SMALL) {
            all.resize(n + 1024);
            rc = g_world_api->find(kHashInventorySetup, all.data(), static_cast<uint32_t>(all.size()), &n);
        }
        if (rc == KILN_OK) {
            for (uint32_t i = 0; i < n; ++i) {
                bool m = false;
                if (!inventory_matches(world, all[i], flags, &m, &code)) return KILN_ERR_INTERNAL;
                if (!m) continue;
                if (total < capacity) out[total] = all[i];
                ++total;
            }
            if (out_count) *out_count = total;
            return total > capacity ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
        }
    }
    if (!E.scan_ok) return KILN_ERR_UNAVAILABLE;
    if (!scan_inventories(world, flags, out, capacity, &total, &code)) {
        LOGE("scanning the world's entities faulted (0x%08lx)", code);
        return KILN_ERR_INTERNAL;
    }
    if (out_count) *out_count = total;
    return total > capacity ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}

// kiln.items.inventory_kinds v1 (GitHub issue #138): find_inventories' matches with their proven kinds. Its guards are
// find_inventories' own (t_find runs first); the kinds are read on the same tick, so the world does not step between.
KilnResult KILN_CALL t_kinds_find(uint32_t flags, KilnInventoryKindRow* out, uint32_t capacity, uint32_t* out_count) {
    if (out_count) *out_count = 0;
    if (!kinds::args_ok(flags, out, capacity)) return KILN_ERR_INVALID_ARGUMENT;
    std::vector<KilnEntity> ids(capacity ? capacity : 256);
    uint32_t n = 0;
    KilnResult rc = t_find(flags, ids.data(), static_cast<uint32_t>(ids.size()), &n);
    if (rc == KILN_ERR_BUFFER_TOO_SMALL) {
        ids.resize(n);
        rc = t_find(flags, ids.data(), static_cast<uint32_t>(ids.size()), &n);
    }
    if (rc != KILN_OK) return rc;
    ids.resize(n);
    const uintptr_t world = g_world.load();
    std::vector<KilnEntity> stock;
    const bool bases = stations_base_stock(&stock);  // false: the bases cannot be read here (no BASE_STORAGE, Unknown)
    return kinds::fill(ids.data(), n, [&](KilnEntity e) {
        kinds::Facts f;
        f.holder = storage_holder(e);
        f.setup = inventory_setup_flags(world, e, &f.setup_flags);
        f.factory = stations_is_factory(e);
        f.base_stock = bases && std::binary_search(stock.begin(), stock.end(), e);
        return kinds::classify(f);
    }, out, capacity, out_count);
}

uint32_t KILN_CALL t_item_count() {
    return g_catalog.load(std::memory_order_acquire) ? static_cast<uint32_t>(g_items.size()) : 0;
}

KilnResult copy_info(const Item& it, KilnItemInfo* out) {
    if (!out || out->size < sizeof(KilnItemInfo)) return KILN_ERR_INVALID_ARGUMENT;
    *out = it.info;
    return KILN_OK;
}

KilnResult KILN_CALL t_item_at(uint32_t index, KilnItemInfo* out) {
    if (!g_catalog.load(std::memory_order_acquire)) return KILN_ERR_UNAVAILABLE;
    if (index >= g_items.size()) return KILN_ERR_NOT_FOUND;
    return copy_info(g_items[index], out);
}

KilnResult KILN_CALL t_item_info(KilnItemId id, KilnItemInfo* out) {
    if (!g_catalog.load(std::memory_order_acquire)) return KILN_ERR_UNAVAILABLE;
    auto it = g_by_id.find(id);
    return it == g_by_id.end() ? KILN_ERR_NOT_FOUND : copy_info(g_items[it->second], out);
}

KilnItemId KILN_CALL t_find_item(KilnStr name) {
    if (!g_catalog.load(std::memory_order_acquire) || !name.ptr || !name.len) return 0;
    const std::string s(name.ptr, name.len);
    if (auto it = g_by_name.find(s); it != g_by_name.end()) return g_items[it->second].info.id;
    if (auto it = g_by_lower.find(lower(s)); it != g_by_lower.end()) return g_items[it->second].info.id;
    return 0;
}

KilnItemId KILN_CALL t_id_of_guid(const uint8_t guid[16]) {
    if (!guid) return 0;
    bool zero = true;
    uint32_t h = 0x811c9dc5u;
    for (int i = 0; i < 16; ++i) {
        zero = zero && guid[i] == 0;
        h = (h ^ guid[i]) * 0x01000193u;
    }
    return zero ? 0 : h;
}

KilnResult KILN_CALL t_status(KilnItemsStatus* out) {
    if (!out || out->size < sizeof(KilnItemsStatus)) return KILN_ERR_INVALID_ARGUMENT;
    std::memset(out, 0, sizeof *out);
    out->size = sizeof *out;
    out->program = static_cast<uint8_t>(g_program.load());
    out->transactions = E.tx_ok && E.op_layout_ok && out->program == KILN_ITEMS_PROGRAM_RUNNING;  // gives and takes
    out->read = E.read_ok && g_world.load() != 0;
    out->catalog = g_catalog.load();
    out->items = t_item_count();
    out->transactions_committed = g_commits.load();
    out->transactions_rolled_back = g_rollbacks.load();
    out->program_updates = g_updates.load();
    {
        std::lock_guard lock(g_mu);
        out->pending = static_cast<uint32_t>(g_pending.size());
    }
    std::lock_guard lock(g_detail_mu);
    std::snprintf(out->detail, sizeof out->detail, "%s",
                  !E.tx_ok          ? "the inventory transaction is not available on this game build"
                  : !E.op_layout_ok ? "item gives and takes are off on this game build: the inventory op record's layout did not resolve"
                                    : g_detail);
    return KILN_OK;
}

KilnResult KILN_CALL t_peek_result(uint64_t ticket, KilnItemsResult* out) {
    if (!ticket || !out || out->size < sizeof(KilnItemsResult)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mu);
    return g_done.peek(ticket, out) ? KILN_OK : KILN_ERR_NOT_FOUND;
}

// ---- v4: item instances ----

// Every entity with an initialized InventorySetup (the holder map of instances.cpp is built from them).
bool list_holders(std::vector<KilnEntity>* out) {
    uint32_t n = 0;
    out->assign(4096, 0);
    KilnResult rc = t_find(0, out->data(), static_cast<uint32_t>(out->size()), &n);
    if (rc == KILN_ERR_BUFFER_TOO_SMALL) {
        out->assign(n + 1024, 0);
        rc = t_find(0, out->data(), static_cast<uint32_t>(out->size()), &n);
    }
    if (rc != KILN_OK) {
        out->clear();
        return false;
    }
    out->resize(n);
    return true;
}

const char* instances_why() {
    return !E.read_ok ? "items.read is off on this build"
           : !E.instances_ok ? "items.instances is off on this build (unknown game build: no offset is guessed)"
           : stamps().exhausted() ? "every stamp of this process is used up (restart the server)"
           : "";
}

KilnResult instance_env(InstanceEnv* env) {
    if (!instances_on() || !E.read_ok) return KILN_ERR_UNAVAILABLE;
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    // The reads need no program: before kiln_items' first update (which records the world) take the core's server
    // world, so item refs work from the first step the world exists in.
    env->world = g_world.load();
    if (!env->world) env->world = g_api->server_world();
    if (!env->world) return KILN_ERR_UNAVAILABLE;
    env->attributes = reinterpret_cast<void*>(g_api->singleton(env->world, KilnStr{"impact::AttributeRegistry", 25}));
    env->step = g_step.load();
    env->list = &list_holders;
    return KILN_OK;
}

KilnResult KILN_CALL t_read_instances(KilnItemsInstance* items, uint32_t count, uint32_t item_size, uint32_t flags) {
    if ((count && !items) || item_size < sizeof(KilnItemsInstance) || (flags & ~KILN_ITEMS_READ_LOCATION))
        return KILN_ERR_INVALID_ARGUMENT;
    InstanceEnv env;
    if (KilnResult rc = instance_env(&env); rc != KILN_OK) return rc;
    return instances_read(env, items, count, item_size, flags);
}

KilnResult KILN_CALL t_read_holder(KilnEntity holder, KilnItemsInstance* out, uint32_t capacity, uint32_t item_size,
                                   uint32_t* out_count, uint8_t* out_initialized) {
    if (out_count) *out_count = 0;
    if (out_initialized) *out_initialized = 0;
    if (holder == 0 || (capacity && !out) || item_size < sizeof(KilnItemsInstance)) return KILN_ERR_INVALID_ARGUMENT;
    InstanceEnv env;
    if (KilnResult rc = instance_env(&env); rc != KILN_OK) return rc;
    return instances_read_holder(env, holder, out, capacity, item_size, out_count, out_initialized);
}

KilnResult KILN_CALL t_instances_status(KilnItemsInstancesStatus* out) {
    if (!out || out->size < sizeof(KilnItemsInstancesStatus)) return KILN_ERR_INVALID_ARGUMENT;
    instances_status(out);
    std::snprintf(out->detail, sizeof out->detail, "%s", instances_why());
    return KILN_OK;
}

// ---- v5: equipment (equip.cpp) ----
KilnResult KILN_CALL t_equip(KilnOwner owner, const KilnItemsEquipRequest* r, KilnItemsEquipDoneFn done, void* user,
                             uint64_t* out_ticket) {
    return kiln::gate_items_front::equip(owner, r, done, user, out_ticket);
}
KilnResult KILN_CALL t_equip_status(KilnItemsEquipStatus* out) { return equip_status(out); }

// ---- v6: equipment sets (sets.cpp) ----
KilnResult KILN_CALL t_set_capture(KilnOwner owner, uint32_t player, KilnSetSnapshotV1* out) {
    return sets_capture(owner, player, out);
}
KilnResult KILN_CALL t_set_release(KilnOwner owner, uint64_t token) { return sets_release(owner, token); }
KilnResult KILN_CALL t_set_status(KilnSetStatusV1* out) { return sets_status(out); }
KilnResult KILN_CALL t_set_plan(KilnOwner owner, uint64_t token, const KilnSetOpV1* entries, uint32_t count, KilnSetPlanV1* out) {
    return sets_plan(owner, token, entries, count, out);
}
KilnResult KILN_CALL t_equip_set(KilnOwner owner, const KilnSetRequestV1* r, KilnSetDoneV1 done, void* user, uint64_t* ticket) {
    return equip_set_submit(owner, r, done, user, ticket);
}
KilnResult KILN_CALL t_set_cancel(uint64_t ticket) { return equip_set_cancel(ticket); }

// ---- v7: gem sockets (pide.cpp) ----
KilnResult KILN_CALL t_socket_roll(KilnOwner owner, const KilnItemsSocketRoll* roll) { return pide_socket_roll(owner, roll); }

// ---- v8: gear (gear.cpp) ----
KilnResult KILN_CALL t_gear_write(KilnOwner owner, const KilnItemsGearRequest* r, KilnItemsGearDoneFn done, void* user,
                                  uint64_t* out_ticket) {
    return kiln::gate_items_front::gear_write(owner, r, done, user, out_ticket);
}
KilnResult KILN_CALL t_gear_read(KilnEntity entity, uint32_t stamp, KilnItemsGearState* out) { return gear_read(entity, stamp, out); }
KilnResult KILN_CALL t_gear_status(KilnItemsGearStatus* out) { return gear_status(out); }

// ---- v8 (P5): rarity rolls at creation (pide.cpp) ----
KilnResult KILN_CALL t_rarity_rolls(KilnOwner owner, const KilnItemsRarityRoll* rolls, uint32_t count, uint32_t roll_size) {
    return pide_rarity_rolls(owner, rolls, count, roll_size);
}
KilnResult KILN_CALL t_roll_status(KilnItemsRollStatus* out) { return pide_roll_status(out); }

// ---- v8 (P3): upgrades, a gear write paid for (gear.cpp) ----
KilnResult KILN_CALL t_gear_upgrade(KilnOwner owner, const KilnItemsUpgradeRequest* r, KilnItemsUpgradeDoneFn done, void* user,
                                    uint64_t* out_ticket) {
    return kiln::gate_items_front::gear_upgrade(owner, r, done, user, out_ticket);
}

// ---- v8 (P7): per-instance power and armour scales (scale.cpp) ----
KilnResult KILN_CALL t_gear_scale(const KilnItemsGearScale* s) {
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    return kiln::gate_items_front::gear_scale(g_owner, s);  // unowned (v8): told under kiln-items' own owner
}
KilnResult KILN_CALL t_gear_scale_by(KilnOwner owner, const KilnItemsGearScale* s) {
    if (owner == 0) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    return kiln::gate_items_front::gear_scale(owner, s);
}
KilnResult KILN_CALL t_gear_scale_read(KilnEntity entity, uint32_t stamp, KilnItemsGearScale* out) {
    return scale_read(entity, stamp, out);
}
KilnResult KILN_CALL t_scale_status(KilnItemsScaleStatus* out) { return scale_status(out); }

// ---- v9 (0.2.0-dev.30.3): renaming a container (rename.cpp) ----
KilnResult KILN_CALL t_container_rename(KilnOwner owner, const KilnItemsRenameRequest* r, KilnItemsRenameDoneFn done, void* user,
                                        uint64_t* out_ticket, KilnItemsRenameResult* out_refusal) {
    return kiln::gate_items_front::rename(owner, r, done, user, out_ticket, out_refusal);
}
KilnResult KILN_CALL t_rename_status(KilnItemsRenameStatus* out) { return rename_status(out); }

KilnResult KILN_CALL t_give_equip(KilnOwner owner, const KilnItemsGiveEquipRequest* r, KilnItemsEquipDoneFn done,
                                void* user, uint64_t* ticket) {
    return kiln::gate_items_front::give_equip(owner, r, done, user, ticket);
}

// kiln.items.layout v1 (GitHub issue 168): equipment layouts, in the equipment sets' queue (equip.cpp)
KilnResult KILN_CALL t_layout_status(KilnSetStatusV1* out) {
    const KilnResult rc = sets_status(out);
    if (rc != KILN_OK || !out->available) return rc;
    char why[160] = "";
    if (!layouts_available(why, sizeof why)) out->available = 0, std::snprintf(out->detail, sizeof out->detail, "%s", why);
    return rc;
}
KilnResult KILN_CALL t_layout_apply(KilnOwner owner, const KilnLayoutRequestV1* r, KilnLayoutDoneV1 done, void* user, uint64_t* ticket) {
    return equip_layout_submit(owner, r, done, user, ticket);
}
const KilnItemsLayoutApiV1 kLayoutTable = {
    {sizeof(KilnItemsLayoutApiV1), KILN_ITEMS_LAYOUT_VERSION},
    &t_layout_status,
    &t_layout_apply,
    sizeof(KilnLayoutRequestV1),
};

const KilnItemsChestApi kKindsTable = {
    {{sizeof(KilnItemsChestApi), KILN_ITEMS_INVENTORY_KINDS_VERSION}, &t_kinds_find},
    &check_chest,
};

const KilnItemsApi kTable = {
    {sizeof(KilnItemsApi), KILN_ITEMS_VERSION},
    &t_give, &t_take, &t_cancel, &t_cancel_owner, &t_read, &t_find,
    &t_item_count, &t_item_at, &t_item_info, &t_find_item, &t_id_of_guid, &t_status,
    &t_fuel, &t_fuel_read, &t_fuel_keep, &t_fuel_keep_end,
    &t_move, &t_container_name, &t_transfer_rule, &t_transfer_listen, &t_transfer_report, &t_transfer_end, &t_status2,
    &t_peek_result,
    &t_read_instances, &t_read_holder, &t_instances_status,
    &t_equip, &t_equip_status,
    &t_set_capture, &t_set_release, &t_set_status, &t_set_plan, &t_equip_set, &t_set_cancel,
    &t_socket_roll,
    &t_gear_write, &t_gear_read, &t_gear_status,
    &t_rarity_rolls, &t_roll_status,
    &t_gear_upgrade,
    &t_gear_scale, &t_gear_scale_read, &t_scale_status,
    &t_container_rename, &t_rename_status,
    &t_give_equip,
    &t_gear_scale_by,
    &t_read_marked,  // 0.2.0-dev.32.12 (take-unchanged)
    &perk_slots_read, &perk_slots_write,
    &item_configs_read, &item_configs_write,
    &loot_game::t_status, &loot_game::t_filter_add, &loot_game::t_filter_end, &loot_game::t_player_set, &loot_game::t_left,
    &loot_game::t_judge_container, &loot_game::t_knowledge_ask, &loot_game::t_knowledge_take,
    &salvage::t_status, &salvage::t_salvage, &salvage::t_salvage_take,
    &xfer_kept_amount,
    &deposit::targets, &deposit::area, &deposit::take,
    &deposit::station_listen, &deposit::station_listening,
};

// ============================================================================================= self-test =======
// Labs only: enabled when <kiln data>/kiln.items/selftest exists at boot. Results: "items selftest: PASS|FAIL ..." lines.
//  - names a container through the game's own rename path (set_string + AddComponent, what the server does for a client's
//    Rename), so a lab world without a named chest has one, and the next autosave carries the name into the save;
//  - when the managed test writes <data>/kiln.items/selftest-run (chest A, chest B, slots), runs a native transfer handler
//    through the game's own quick stack / move all (see selftest_handler below).
namespace {
bool g_st_enabled = false;
int g_st_phase = 0;
uint64_t g_st_wait_until = 0;
std::filesystem::path g_st_dir;
KilnEntity g_st_named = 0;
}  // namespace

void selftest_init() {
    char buf[1024];
    size_t len = 0;
    if (g_api->path(KILN_PATH_DATA, buf, sizeof buf, &len) != KILN_OK) return;
    std::error_code ec;
    const std::u8string dir(reinterpret_cast<const char8_t*>(buf), len);
    g_st_dir = std::filesystem::path(dir) / "kiln.items";
    if (!std::filesystem::exists(g_st_dir / "selftest", ec)) return;
    g_st_enabled = true;
    LOGI("items selftest enabled (%s)", reinterpret_cast<const char*>(g_st_dir.u8string().c_str()));
}

void selftest_name_chest() {
    if (!E.names_ok || !E.has_set_string || !E.has_add_component) {
        LOGI("items selftest: SKIP naming (no names / set_string / AddComponent on this build)");
        g_st_phase = 99;
        return;
    }
    const uintptr_t world = g_api->server_world();
    KilnEntity ids[256];
    uint32_t n = 0;
    t_find(KILN_ITEMS_FIND_CONTAINERS | KILN_ITEMS_FIND_NONEMPTY, ids, 256, &n);
    n = std::min<uint32_t>(n, 256);
    char name[160];
    for (uint32_t i = 0; i < n; ++i) {  // a chest that already carries a name (from the save): nothing to do
        uint32_t len = 0;
        if (name_of(world, ids[i], name, sizeof name, &len) == KILN_OK) {
            g_st_named = ids[i];
            LOGI("items selftest: PASS a container from the save is already named: entity %u is \"%s\"", ids[i], name);
            g_st_phase = 99;
            return;
        }
    }
    KilnEntity pick = 0;
    for (uint32_t i = 0; i < n; ++i) pick = (pick == 0 || ids[i] < pick) ? ids[i] : pick;
    if (pick == 0) {
        LOGI("items selftest: FAIL naming: no non-empty container in the world");
        g_st_phase = 99;
        return;
    }
    char msg[200];
    if (!name_set_for_lab(world, pick, "Kiln Lab Ores", msg, sizeof msg)) {
        LOGI("items selftest: FAIL naming entity %u: %s", pick, msg);
        g_st_phase = 99;
        return;
    }
    g_st_named = pick;
    LOGI("items selftest: %s", msg);
    g_st_phase = 2;  // read it back next step
}

// ---- the native handler scenario (docs/kiln/modding/inventory.md "Native handlers") ----
// Written by the managed test when it is done: <data>/kiln.items/selftest-run holds "A B" (two containers). A handler is
// registered with transfer_listen, then the game's own move all runs from A to B through kiln.items' move: the handler
// keeps one stack, moves another itself, and (second pass) cancels. The inventories before and after say what happened;
// the ledger puts everything back. Result lines: "items selftest: PASS|FAIL handler ..."; the file selftest-run.done.
constexpr KilnOwner kScOwner = 0x5e1f7e57;  // the self-test's own owner id
struct Scenario {
    int stage = 0;
    KilnEntity a = 0, b = 0;
    KilnSlotId keep = 0, pre = 0;
    uint32_t keep_item = 0, keep_count = 0, pre_item = 0, pre_count = 0;
    std::vector<KilnItemsSlot> a0, b0;
    bool cancel = false;
    uint64_t handle = 0;
    uint32_t calls = 0, ev_kind = 0, read_n = 0, pre_moved = 0, name_len = 0;
    KilnEntity ev_from = 0, ev_to = 0;
    std::vector<KilnItemsMoveChange> ledger;
    size_t restoring = 0;
    uint32_t done = 0, canceled = 0;
    int status = -1;
    int failures = 0;
    std::string report;
} g_sc;

std::vector<KilnItemsSlot> read_all(KilnEntity e) {
    std::vector<KilnItemsSlot> v(256);
    KilnItemsInventory info{};
    info.size = sizeof info;
    uint32_t n = 0;
    t_read(e, &info, v.data(), static_cast<uint32_t>(v.size()), &n);
    v.resize(n);
    return v;
}

uint32_t held(const std::vector<KilnItemsSlot>& v) {
    uint32_t n = 0;
    for (const auto& s : v) n += (s.item && s.count) ? s.count : 0;
    return n;
}

bool same_slots(const std::vector<KilnItemsSlot>& x, const std::vector<KilnItemsSlot>& y) {
    if (x.size() != y.size()) return false;
    for (size_t i = 0; i < x.size(); ++i)
        if (x[i].slot != y[i].slot || x[i].item != y[i].item || x[i].count != y[i].count) return false;
    return true;
}

void sc_line(bool ok, const char* fmt, ...) {
    char b[512];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    g_sc.failures += !ok;
    LOGI("items selftest: %s %s", ok ? "PASS" : "FAIL", b);
    g_sc.report += std::string(ok ? "PASS " : "FAIL ") + b + "\n";
}

void KILN_CALL sc_handler(const KilnItemsTransferEvent* ev, const KilnItemsTransferHost* host, void*) {
    if (ev->from != g_sc.a || ev->to != g_sc.b) return;
    ++g_sc.calls;
    g_sc.ev_kind = ev->kind;
    g_sc.ev_from = ev->from;
    g_sc.ev_to = ev->to;
    KilnItemsSlot slots[256];
    g_sc.read_n = host->read(ev->ctx, ev->from, slots, 256);
    char name[16];
    g_sc.name_len = host->name(ev->ctx, ev->from, name, sizeof name);
    if (!g_sc.cancel) host->keep(ev->ctx, g_sc.keep);
    g_sc.pre_moved = host->move(ev->ctx, g_sc.pre, ev->to, 0);
    if (g_sc.cancel) host->cancel(ev->ctx);
}

void sc_finish();
void sc_submit_move_all();
void sc_restore_next();

void KILN_CALL sc_restore_done(const KilnItemsMoveResult* r, void*) {
    if (r->status != KILN_ITEMS_DONE) sc_line(false, "handler: restoring a stack failed: status %d %s", r->status, r->message);
    sc_restore_next();
}

void sc_restore_next() {
    if (g_sc.restoring < g_sc.ledger.size()) {
        const KilnItemsMoveChange& c = g_sc.ledger[g_sc.restoring++];
        KilnItemsMoveRequest q{};
        q.size = sizeof q;
        q.kind = KILN_MOVE_STACK;
        q.from = g_sc.b;
        q.to = g_sc.a;
        q.slot = c.to_slot;
        q.count = c.amount;
        q.to_slot = c.from_slot;
        if (t_move(kScOwner, &q, &sc_restore_done, nullptr, nullptr) != KILN_OK) sc_restore_next();
        return;
    }
    auto a1 = read_all(g_sc.a), b1 = read_all(g_sc.b);
    sc_line(same_slots(a1, g_sc.a0) && same_slots(b1, g_sc.b0), "handler: pass %d restored by its ledger, both containers slot for slot as before (%zu piece(s))",
            g_sc.stage, g_sc.ledger.size());
    if (g_sc.stage == 1) {
        g_sc.stage = 2;
        g_sc.cancel = true;
        sc_submit_move_all();
    } else {
        sc_finish();
    }
}

void KILN_CALL sc_move_done(const KilnItemsMoveResult* r, void*) {
    auto a1 = read_all(g_sc.a), b1 = read_all(g_sc.b);
    g_sc.done = r->done;
    g_sc.canceled = r->canceled;
    g_sc.status = r->status;
    g_sc.ledger.assign(r->changes, r->changes + r->change_count);
    const uint32_t a0n = held(g_sc.a0), a1n = held(a1), b0n = held(g_sc.b0), b1n = held(b1);
    if (!g_sc.cancel) {
        const KilnItemsSlot* kept = nullptr;
        for (const auto& s : a1) if (s.slot == g_sc.keep) kept = &s;
        sc_line(g_sc.calls == 1 && g_sc.ev_kind == KILN_TRANSFER_MOVE_ALL && g_sc.ev_from == g_sc.a && g_sc.ev_to == g_sc.b,
                "handler: the game's move all ran the handler once: kind %u, %u -> %u, it read %u slots, name length %u", g_sc.ev_kind,
                g_sc.ev_from, g_sc.ev_to, g_sc.read_n, g_sc.name_len);
        sc_line(kept && kept->item == g_sc.keep_item && kept->count == g_sc.keep_count && a1n == g_sc.keep_count,
                "handler: keep: slot %u:%u still holds its %u x 0x%08x, everything else left %u (%u items)", KILN_SLOT_INVENTORY(g_sc.keep),
                KILN_SLOT_INDEX(g_sc.keep), g_sc.keep_count, g_sc.keep_item, g_sc.a, a0n - a1n);
        sc_line(g_sc.pre_moved == g_sc.pre_count && b1n == b0n + (a0n - g_sc.keep_count) && r->status == KILN_ITEMS_DONE && r->done == a0n - g_sc.keep_count,
                "handler: it moved a stack itself first (%u of 0x%08x), the game moved the rest: %u items in all, B %u -> %u", g_sc.pre_moved,
                g_sc.pre_item, r->done, b0n, b1n);
    } else {
        sc_line(g_sc.calls == 1 && r->canceled == 1 && a1n == a0n - g_sc.pre_count && g_sc.pre_moved == g_sc.pre_count && r->done == g_sc.pre_count,
                "handler: cancel: the game's move all did not run; only the handler's own move happened (%u items, canceled %u, A %u -> %u)", r->done,
                r->canceled, a0n, a1n);
    }
    g_sc.restoring = 0;
    sc_restore_next();
}

void sc_submit_move_all() {
    g_sc.calls = 0;
    g_sc.pre_moved = 0;
    g_sc.ledger.clear();
    KilnItemsMoveRequest q{};
    q.size = sizeof q;
    q.kind = KILN_MOVE_ALL;
    q.from = g_sc.a;
    q.to = g_sc.b;
    if (t_move(kScOwner, &q, &sc_move_done, nullptr, nullptr) != KILN_OK) {
        sc_line(false, "handler: the move all was refused");
        sc_finish();
    }
}

void sc_finish() {
    t_transfer_end(g_sc.handle);
    g_sc.stage = 3;
    LOGI("items selftest: handler scenario done, %d failure(s)", g_sc.failures);
    std::error_code ec;
    std::filesystem::remove(g_st_dir / "selftest-run", ec);
    if (FILE* f = _wfopen((g_st_dir / "selftest-run.done").c_str(), L"wb")) {
        std::fprintf(f, "%s%s\n", g_sc.report.c_str(), g_sc.failures ? "RESULT fail" : "RESULT ok");
        std::fclose(f);
    }
}

void sc_start() {
    std::ifstream in(g_st_dir / "selftest-run");
    unsigned a = 0, b = 0;
    if (!(in >> a >> b) || a == 0 || b == 0) return;
    g_sc = Scenario{};
    g_sc.a = a;
    g_sc.b = b;
    g_sc.a0 = read_all(a);
    g_sc.b0 = read_all(b);
    // two stacks of different items in A: the first is kept, the second the handler moves itself
    for (const auto& s : g_sc.a0) {
        if (!s.item || !s.count || s.category != 4) continue;
        if (!g_sc.keep) { g_sc.keep = s.slot; g_sc.keep_item = s.item; g_sc.keep_count = s.count; }
        else if (s.item != g_sc.keep_item && !g_sc.pre) { g_sc.pre = s.slot; g_sc.pre_item = s.item; g_sc.pre_count = s.count; }
    }
    if (!g_sc.keep || !g_sc.pre) {
        sc_line(false, "handler: container %u needs two stacks of different items", a);
        sc_finish();
        return;
    }
    if (t_transfer_listen(kScOwner, &sc_handler, nullptr, &g_sc.handle) != KILN_OK) {
        sc_line(false, "handler: transfer_listen refused: %s", "see kiln.log");
        sc_finish();
        return;
    }
    g_sc.stage = 1;
    LOGI("items selftest: handler scenario on %u -> %u: keep %u:%u (0x%08x x%u), pre-move %u:%u (0x%08x x%u)", a, b,
         KILN_SLOT_INVENTORY(g_sc.keep), KILN_SLOT_INDEX(g_sc.keep), g_sc.keep_item, g_sc.keep_count, KILN_SLOT_INVENTORY(g_sc.pre),
         KILN_SLOT_INDEX(g_sc.pre), g_sc.pre_item, g_sc.pre_count);
    sc_submit_move_all();
}

void selftest_pre(uint64_t step) {
    if (!g_st_enabled) return;
    if (g_st_phase == 99 && g_sc.stage == 0 && (step & 15) == 0) {
        std::error_code ec;
        if (std::filesystem::exists(g_st_dir / "selftest-run", ec)) sc_start();
        return;
    }
    if (g_st_phase >= 99) return;
    if (g_st_phase == 0) {
        if (g_program.load() != KILN_ITEMS_PROGRAM_RUNNING || !g_catalog.load() || !g_api->server_world()) return;
        g_st_wait_until = step + 50;
        g_st_phase = 1;
        return;
    }
    if (step < g_st_wait_until) return;
    if (g_st_phase == 1) return selftest_name_chest();
    if (g_st_phase == 2) {
        char name[160];
        uint32_t len = 0;
        const KilnResult rc = name_of(g_api->server_world(), g_st_named, name, sizeof name, &len);
        if (rc == KILN_OK && std::strcmp(name, "Kiln Lab Ores") == 0)
            LOGI("items selftest: PASS container_name read back: entity %u is \"%s\"", g_st_named, name);
        else
            LOGI("items selftest: FAIL container_name read back: entity %u -> result %d, \"%s\"", g_st_named, rc, rc == KILN_OK ? name : "");
        g_st_phase = 99;
    }
}

// ============================================================================================= boot ============

// Non-function address lookup (items/SortTakeNext branch target only).
bool sym_addr(const char* name, uintptr_t* out) {
    *out = 0;
    return g_api->symbol(KilnStr{name, std::strlen(name)}, out) == KILN_OK && *out != 0;
}
bool cst(const char* name, int64_t* out) {
    return g_api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK;
}
bool feat(const char* name) { return g_api->feature(KilnStr{name, std::strlen(name)}); }

void resolve() {
    namespace gf = kiln::gate::functions;
    bool ok = feat("items.transaction") && gf::items::inventoryTxCtor::is_resolved() &&
              gf::items::inventoryTxInit::is_resolved() && gf::items::inventoryAddItems::is_resolved() &&
              gf::items::inventoryRemoveItems::is_resolved() && gf::items::inventoryCommit::is_resolved() &&
              gf::items::inventoryRollback::is_resolved() && gf::items::inventoryFreeArrays::is_resolved() &&
              gf::world::readOther::is_resolved() && gf::items::jobStorage::is_resolved() &&
              gf::content::itemRegistryFind::is_resolved();
    int64_t result = 0;
    ok = ok && cst("items/tx.result", &result) && cst("items/tx.ops", &E.tx_ops) &&
         cst("items/tx.operator", &E.tx_operator) && cst("items/setup.operator", &E.setup_operator) &&
         cst("items/item.flags", &E.item_flags) && cst("items/item.max_stack", &E.item_max_stack) &&
         cst("items/setup_c.initialized", &E.setup_initialized) && cst("world.storage", &E.world_storage);
    // Plausibility: the tx ends with the result-flags byte; the setup block's operator lands at the tx's operator.
    ok = ok && result > 0x7000 && result < 0x10000 && E.setup_operator < static_cast<int64_t>(kSetupBlock) &&
         E.tx_ops < 0x200;
    E.tx_size = (result + 8 + 15) & ~15ll;
    E.tx_layout_ok = ok && resolve_transaction_accessors(cst, E.tx_size, &E);
    if (ok && !E.tx_layout_ok)
        LOGW("inventory transactions held: the transaction's accessor captures (@items/InventoryTxInit.accessors) are missing "
             "or outside the transaction");
    ok = E.tx_layout_ok;
    // Only the op-list readers need the op record (transaction_layout.h): without it they refuse with a reason and every
    // other transaction user (moves, transfers, dye, craft and lock payments, ...) stays on.
    E.op_layout_ok = ok && resolve_op_layout(cst, &E);
    if (ok && !E.op_layout_ok)
        LOGW("Kiln's item gives, takes, recipes, equipment gives, gem forge actions, gear upgrade payments and station fills "
             "held: the op record's captures (items/op.*) are missing or outside the record; moves, transfers and payments "
             "stay on");
    E.recipe_ok = feat("items.recipe") && gf::items::recipeApply::is_resolved() &&
                  gf::content::recipeFind::is_resolved() && resolve_recipe_layout(true, cst, &E.recipe_layout);
    if (feat("items.recipe") && !E.recipe_ok) {
        LOGW("recipe-result gives held: their recipe/station-argument layout or functions did not resolve; other item actions stay on");
    }
    // Shared by the transaction checks, reading, the scan and the catalog.
    const bool common = gf::items::componentMapFind::is_resolved() && gf::world::getComponent::is_resolved() &&
                        cst("items/registry.components", &E.registry_components) &&
                        cst("items/registry.items", &E.registry_items) && cst("items/hmap.capacity", &E.hmap_capacity) &&
                        cst("items/hmap.count", &E.hmap_count) && cst("items/hmap.bits", &E.hmap_bits) &&
                        cst("items/hmap.keys", &E.hmap_keys) && cst("items/hmap.values", &E.hmap_values) &&
                        cst("world.storage", &E.world_storage);
    E.tx_ok = ok && common;
    E.read_ok = feat("items.read") && common && gf::content::itemRegistryFind::is_resolved() &&
                cst("items/setup_c.initialized", &E.setup_initialized) && cst("items/item.flags", &E.item_flags);
    E.catalog_ok = feat("items.catalog") && common && cst("items/item.max_stack", &E.item_max_stack);
    E.scan_ok = feat("items.scan") && E.read_ok && cst("items/storage.entities", &E.storage_entities);
    E.program_ok = feat("items.program") && common && gf::world::registerProgram::is_resolved() &&
                   gf::world::registerAllPrograms::is_resolved() && gf::world::iterBegin::is_resolved() &&
                   cst("items/world.program_count", &E.program_count);
    const bool pide = E.tx_ok && pide_install(g_api, g_owner);
    LOGI("gear options at creation (KILN_ITEMS_UNLOCK, KILN_ITEMS_GEM_SLOT): %s", pide ? "on" : "OFF (items.pide_options)");
    LOGI("gem sockets on any gear (GEM_SLOT_ANY, DYE, DURABILITY, gemSlotOverride, socket_roll): %s",
         pide_sockets_available() ? "on" : "OFF (gems.sockets)");
    // v8 (P5): rarity rolls at creation, a second mid hook in createPide (feature items.gear.rolls)
    const bool rolls = pide_install_rolls(g_api, g_owner);
    LOGI("rarity rolls at creation (rarity_rolls): %s", rolls ? "on" : "OFF (items.gear.rolls)");
    // v3 (docs/re/items.md sections 13 and 14)
    {
        const bool qs = gf::items::quickStack::is_resolved() && gf::items::moveAll::is_resolved();
        const bool mv = gf::items::slotTransfer::is_resolved();
        const bool area = gf::items::areaDeposit::is_resolved();
        E.move_ok = E.tx_ok && feat("items.move") && qs && mv;
        E.transfer_ok = E.tx_ok && feat("items.transfer") && qs && area;
        // 0.2.0-dev.32.11 (docs/re/items.md section 25): items received (a hook on the commit reads the op list) and moves
        // like a pickup (a committing move arms the commit's pickup notice). Every offset must lie inside its record.
        {
            int64_t put_moved = 0, take_moved = 0, take = 0, pickup = 0;
            const bool op = cst("items/op.type", &E.op_type) && cst("items/op.item", &E.op_item) &&
                            cst("items/op.amount", &E.op_amount) && cst("items/op.pide", &E.op_pide) &&
                            cst("items/op.stride", &E.op_stride) && cst("items/op.put_moved", &put_moved) &&
                            cst("items/op.take_moved", &take_moved) && cst("items/op.take", &take) && E.op_stride > 0 &&
                            E.op_type < E.op_stride && E.op_item + 4 <= E.op_stride && E.op_amount + 2 <= E.op_stride &&
                            E.op_pide + 4 <= E.op_stride && put_moved > 0 && put_moved < 256 && take_moved > 0 &&
                            take_moved < 256 && take > 0 && take < 256;
            E.op_put_moved = static_cast<uint8_t>(put_moved);
            E.op_take_moved = static_cast<uint8_t>(take_moved);
            E.op_take = static_cast<uint8_t>(take);
            const bool words = cst("items/tx.flags", &E.tx_flags) && cst("items/tx.source", &E.tx_source) &&
                               cst("items/tx.pickup", &pickup) && pickup > 0 && pickup < 256 && E.tx_flags > 0 &&
                               E.tx_flags < E.tx_size && E.tx_source > 0 && E.tx_source + 4 <= E.tx_size &&
                               E.tx_operator + 4 <= E.tx_size;
            E.tx_pickup = static_cast<uint8_t>(pickup);
            const bool guards = cst("items/tx.guard_flags", &E.tx_guard_flags) && cst("items/tx.empty_state", &E.tx_empty_state) &&
                                cst("items/tx.touched_count", &E.tx_touched_count) && E.tx_guard_flags == E.tx_flags &&
                                E.tx_empty_state > 0 && E.tx_touched_count > 0 && E.tx_touched_count + 8 <= E.tx_size;
            E.received_ok = E.tx_ok && feat("items.received") && op && words && guards &&
                            gf::items::componentMapFind::is_resolved();
            // 1.0.0 (docs/re/items.md section 25 "A stack thrown away"): the contents of what is no player (listen_contents)
            int64_t destroy = 0;
            E.contents_ok = E.received_ok && feat("items.contents") && cst("items/op.destroy", &destroy) && destroy > 0 &&
                            destroy < 256 && destroy != take && destroy != take_moved && destroy != put_moved &&
                            gf::items::inventoryDestroyStack::is_resolved();
            E.op_destroy = static_cast<uint8_t>(destroy);
            E.pickup_move_ok = E.move_ok && feat("items.move.pickup") && words && cst("items/tx.knowledge", &E.tx_knowledge) &&
                               E.tx_knowledge > 0 && E.tx_knowledge + 8 <= E.tx_size;
            LOGI("container contents (kiln.items.received listen_contents): %s", E.contents_ok ? "on" : "OFF (items.contents)");
            LOGI("items received (kiln.items.received): %s; moves like a pickup (KILN_ITEMS_MOVE_AS_PICKUP): %s",
                 E.received_ok ? "on" : "OFF (items.received)", E.pickup_move_ok ? "on" : "OFF (items.move.pickup)");
        }
        // EMBER #1 (feature items.transfer.sort): three sites in the game's sort where a keep rule's stack stays in its
        // slot; the frame offsets must look like the sort handler's (the page array below rbp, the transaction above it)
        {
            int64_t pages = 0;
            E.sort_ok = E.transfer_ok && feat("items.transfer.sort") &&
                        gf::gameplay::inventorySort::tap_sortTxReady::is_resolved() &&
                        gf::gameplay::inventorySort::tap_sortTake::is_resolved() &&
                        sym_addr("items/SortTakeNext", &E.sort_take_next) &&
                        gf::gameplay::inventorySort::tap_sortPut::is_resolved() &&
                        cst("items/sort.tx", &E.sort_tx) && cst("items/sort.pages", &pages) &&
                        cst("items/sort.input", &E.sort_input) && cst("gameplay/pi.sort.target", &E.sort_target);
            E.sort_pages = static_cast<int8_t>(static_cast<uint8_t>(pages));  // a disp8 below rbp ([rbp-0x48])
            if (E.sort_ok && !(E.sort_tx > 0 && E.sort_tx < 0x8000 && (E.sort_tx & 7) == 0 && E.sort_pages < 0 && (E.sort_pages & 7) == 0 &&
                               E.sort_input > 0 && E.sort_input < 0x200 && (E.sort_input & 7) == 0 && E.sort_target > 0 &&
                               E.sort_target < 0x5C0 && (E.sort_target & 3) == 0)) {
                E.sort_ok = false;
                LOGW("the sort's keep hooks are off: its frame layout (tx 0x%llx, pages %lld, input 0x%llx, target 0x%llx) is not the one "
                     "kiln.items knows", static_cast<unsigned long long>(E.sort_tx), static_cast<long long>(E.sort_pages),
                     static_cast<unsigned long long>(E.sort_input), static_cast<unsigned long long>(E.sort_target));
            }
        }
        const bool has_set_string = gf::items::setString::is_resolved();
        const bool has_add_component = gf::items::addComponent::is_resolved();
        E.has_set_string = has_set_string;
        E.has_add_component = has_add_component;
        int64_t s_cap = 0, s_keys = 0, s_vals = 0, s_cnt = 0;
        E.names_ok = E.read_ok && feat("items.names") && cst("items/strings.bitmap", &E.strings_bitmap) && has_set_string &&
                     cst("items/strings.capacity", &s_cap) && cst("items/strings.keys", &s_keys) &&
                     cst("items/strings.values", &s_vals) && cst("items/strings.count", &s_cnt);
        // the string table's map must have the item registry's layout, relative to its bitmap pointer
        if (E.names_ok &&
            !(s_cap - E.strings_bitmap == E.hmap_capacity - E.hmap_bits && s_keys - E.strings_bitmap == E.hmap_keys - E.hmap_bits &&
              s_vals - E.strings_bitmap == E.hmap_values - E.hmap_bits && s_cnt - E.strings_bitmap == E.hmap_count - E.hmap_bits)) {
            E.names_ok = false;
            LOGW("container names off: the string table's map layout differs from the item registry's");
        }
        // v9 (0.2.0-dev.30.3): renames make the rename handler's calls: set_string with the old id, the tracked write of
        // the name component (captured at the handler's call), AddComponent; and refuse before the string table is full
        // (the insert's fixed limit and its record pool, captured from the insert; both offsets must agree with the map)
        {
            const bool has_write_tick = gf::items::writeComponentTick::is_resolved();
            E.has_write_tick = has_write_tick;
            int64_t used = 0, limit = 0, map = 0, pool_cap = 0, pool_used = 0;
            E.rename_ok = E.names_ok && has_add_component && has_write_tick && feat("items.rename") && cst("items/strings.used", &used) &&
                          cst("items/strings.limit", &limit) && cst("items/strings.map", &map) &&
                          cst("items/strings.pool_cap", &pool_cap) && cst("items/strings.pool_used", &pool_used) &&
                          map == E.strings_bitmap - E.hmap_bits && map + pool_used == used && limit > 0 && limit <= (1 << 20) &&
                          pool_cap > 0 && pool_cap < 0x1000;
            if (E.rename_ok) {
                E.strings_used = used;
                E.strings_limit = limit;
                E.strings_pool_cap = map + pool_cap;
            } else if (E.names_ok && feat("items.rename")) {
                LOGW("container renames off: the string table's insert does not match (used 0x%llx, map 0x%llx, pool 0x%llx/0x%llx)",
                     static_cast<unsigned long long>(used), static_cast<unsigned long long>(map),
                     static_cast<unsigned long long>(pool_used), static_cast<unsigned long long>(pool_cap));
            }
            rename_resolved();
        }
        // a mod's move is only ever as good as what the game's functions return: refuse a transaction layout whose result
        // bytes do not fit the 12-byte results the code reads
        gate_features();
    }
    E.fuel_ok = E.tx_ok && feat("items.fuel") && gf::items::writeOther::is_resolved() &&
                gf::items::jobTracker::is_resolved() && gf::items::jobWriteFlag::is_resolved() &&
                gf::items::attrFind::is_resolved() && gf::items::attrChanged::is_resolved();
    // v4 (docs/kiln/services/items.md "Item instances"): the entity id counter (captured twice: createEntity and the
    // command queues' setup, which must agree) and the record builder's attribute ids. Any missing: no stamps, no reads.
    {
        int64_t next_id = 0, queue_ptr = 0, d = 0, dm = 0, f = 0, fm = 0, l = 0;
        E.instances_ok = E.read_ok && feat("items.instances") && gf::items::attrFind::is_resolved() &&
                         cst("items/storage.next_id", &next_id) && cst("items/queue.next_id", &queue_ptr) &&
                         cst("items/attr.durability", &d) && cst("items/attr.durability_max", &dm) &&
                         cst("items/attr.fuel", &f) && cst("items/attr.fuel_max", &fm) && cst("items/attr.level", &l) &&
                         next_id > 0 && next_id < 0x10000 && (next_id & 3) == 0 && queue_ptr > 0 && queue_ptr < 0x100 &&
                         d && dm && f && fm && l && d != dm && f != fm;
        if (E.instances_ok) {
            E.storage_next_id = next_id;
            E.attr_durability = static_cast<uint32_t>(d);
            E.attr_durability_max = static_cast<uint32_t>(dm);
            E.attr_fuel = static_cast<uint32_t>(f);
            E.attr_fuel_max = static_cast<uint32_t>(fm);
            E.attr_level = static_cast<uint32_t>(l);
        }
    }
    // v5 (docs/re/items.md section 16): the game's equip and unequip (via kiln.gate.functions); they also need kiln.world (equip.cpp)
    E.equip_ok = E.tx_ok && E.read_ok && feat("items.equip") &&
                 gf::items::equipItem::is_resolved() && gf::items::unequipItem::is_resolved();
    // v6 (chapter 10): equipment sets stage many equips on one transaction and must know when the commit would roll back
    // by itself. Its three guards are captured from the commit's first bytes and must agree with the transaction layout
    // sigdb already has: the flags byte is tx.flags, the touched count follows the touched array's pointer.
    {
        int64_t flags = 0, touched = 0;
        E.commit_guards_ok = (E.move_ok || E.equip_ok) && cst("items/tx.guard_flags", &E.tx_guard_flags) &&
                    cst("items/tx.empty_state", &E.tx_empty_state) && cst("items/tx.touched_count", &E.tx_touched_count) &&
                    cst("items/tx.flags", &flags) && cst("items/tx.touched", &touched) && E.tx_guard_flags == flags &&
                    E.tx_touched_count == touched + 8 && E.tx_empty_state > 0 && E.tx_empty_state < 0x100 &&
                    (E.tx_empty_state & 7) == 0 && E.tx_touched_count + 8 <= E.tx_size;
        E.sets_ok = E.equip_ok && E.instances_ok && feat("items.equip_sets") && E.commit_guards_ok;
        if (!E.sets_ok && E.equip_ok && feat("items.equip_sets"))
            LOGW("equipment sets off: the commit's guards (0x%llx, 0x%llx, 0x%llx) do not agree with the transaction layout",
                 static_cast<unsigned long long>(E.tx_guard_flags), static_cast<unsigned long long>(E.tx_empty_state),
                 static_cast<unsigned long long>(E.tx_touched_count));
    }
    const auto hooks_v2 = []() -> const KilnHooksApi* {
        if (!g_api || !g_api->service) return nullptr;
        const auto* h = static_cast<const KilnHooksApi*>(
            g_api->service(KilnStr{KILN_HOOKS_SERVICE, sizeof(KILN_HOOKS_SERVICE) - 1}, KILN_HOOKS_VERSION));
        return h && h->header.version == KILN_HOOKS_VERSION && h->header.size >= sizeof(KilnHooksApi) ? h : nullptr;
    };
    E.give_equip_ok = E.sets_ok && E.move_ok && feat("items.give_equip") && gf::items::selectEquipment::is_resolved() &&
                      qualified_code(hooks_v2(), gf::items::selectEquipment::address(), kSelectEquipmentCode);
    if (E.give_equip_ok && !E.op_layout_ok) {  // a give-and-equip checks its op list (engine.cpp give_equip_run)
        E.give_equip_ok = false;
        LOGW("give-and-equip off: the inventory op record's layout did not resolve on this build");
    }
    // #139 (docs/re/items.md section 22): instance-backed arrows, spells and bait (eternal spells). The feature's probes
    // are the in-place branches of EquipItem and UnequipItem and the commit's IsEquipped write; the kind leaf is called.
    E.give_equip_instance_ammo_ok = E.give_equip_ok && feat("items.give_equip.instance_ammo") &&
                                    gf::items::equipLocationKind::is_resolved() &&
                                    qualified_code(hooks_v2(), gf::items::equipLocationKind::address(), kEquipLocationKindCode);
    E.equip_in_place_ok = E.equip_ok && E.give_equip_instance_ammo_ok;
    if (E.give_equip_ok)
        LOGI("give-and-equip: instance-backed ammo (eternal spells) %s", E.give_equip_instance_ammo_ok ? "on" : "OFF");
    if (E.tx_ok) {
        g_tx = static_cast<uint8_t*>(VirtualAlloc(nullptr, static_cast<SIZE_T>(E.tx_size), MEM_COMMIT | MEM_RESERVE,
                                                  PAGE_READWRITE));
        if (!g_tx) E.tx_ok = false;
    }
    LOGI("resolved: transaction %s (tx %lld bytes), read %s, catalog %s, scan %s, own program registration %s, recipe path %s, "
         "tracked Fuel writes %s, moves %s, transfer hooks %s (a sort keeps their stacks: %s), container names %s (renames %s), item instances %s, equip %s, "
         "equipment sets %s",
         E.tx_ok ? "on" : "OFF", static_cast<long long>(E.tx_size), E.read_ok ? "on" : "OFF",
         E.catalog_ok ? "on" : "OFF", E.scan_ok ? "on" : "OFF", E.program_ok ? "possible" : "OFF",
         E.recipe_ok ? "on" : "OFF", E.fuel_ok ? "on" : "OFF", E.move_ok ? "on" : "OFF", E.transfer_ok ? "possible" : "OFF", E.sort_ok ? "possible" : "OFF",
         E.names_ok ? "on" : "OFF", E.rename_ok ? "on" : "OFF", E.instances_ok ? "on" : "OFF", E.equip_ok ? "possible" : "OFF",
         E.sets_ok ? "possible" : "OFF");
    // dev.28 (chapter 16b): the durability debit's functions and frames; needs the attribute lookup and the item reads
    E.wear_ok = wear::resolve(g_api, g_owner);  // resolve also lowers the row when an item-service prerequisite is off
    // Prepare availability; the first valid tool-wear rule request installs the hooks.
    if (E.wear_ok) toolwear::install(g_api, g_owner);
    xfer_init();  // after every symbol above: a lab switch may install the hooks right now
    gems_resolve();  // gem wave G3: the forge actions (kiln.gemcraft), after the transaction symbols
    stations_resolve();  // kiln.stations: bases, stations, the game's fill (after the transaction symbols)
    containers::resolve();  // 1.0: containers that take only some items (after the transfer symbols; nothing hooked yet)
    basestock_resolve();  // 0.2.0-dev.32.3: the live crafting-stock overlay (kiln.internal.basestock)
    upgrades::resolve();  // 1.0: what containers can be upgraded to (nothing hooked yet)
    client_stations_resolve();  // kiln.stations.client (0.2.0-dev.31.13): the client world's station cache
    client_items_resolve();     // kiln.items.client (0.2.0-dev.32.13): client-world reads, the local player's moves
    dyes_resolve();      // registered sources in the tinting screen and Tint's own transaction
    gear_resolve();      // v8: gear writes (after the tracked writes and the item instances)
    perks_resolve(g_api, g_owner);
    item_configs_resolve(g_api, g_owner);
    loot_game::resolve(g_api, g_owner);
    salvage::resolve(g_api, g_owner);
    scale_resolve(g_api, g_owner);  // v8 (P7): power and armour scales (hooks only at the first scale)
    fishing_resolve();              // 1.0 (kiln#331): fishing.catch_count (lazy mid-hook on WaitForLootFish)
}

void register_main();

void KILN_CALL on_ready(void*) {
    if (!kiln::gate::functions::bound()) kiln::gate::functions::bind_from(g_api);
    // The transform codec (../world/transform_layout.h) reads CurrentTransform's fields by name; its source is per DLL,
    // so kiln.items resolves its own copy once here (stations' base lookup and the client position read use positions).
    {
        const auto* t = static_cast<const KilnTypesApi*>(g_api->service(KilnStr{KILN_TYPES_SERVICE, std::strlen(KILN_TYPES_SERVICE)}, KILN_TYPES_VERSION));
        std::string why;
        if (!kw::read_transform_source(t, "keen::ecs::CurrentTransform", "transform", kw::kTransformMinSize, &kw::g_transform_source, &why))
            LOGW("transform fields: %s (entity positions %s)", why.c_str(),
                 kw::g_transform_source.positions(kw::kTransformMinSize) ? "still read" : "are not read: station bases and client positions are off");
    }
    storage_ready();
    fishing_ready();  // 1.0 (kiln#331): the item fields fishing.catch_count needs, from kiln.types (it starts after kiln.items)
    gather_ready();   // 1.0 (kiln#496): kiln.gather (hooks only at the first listener)
    note_setup(kiln_component_changes_find(g_api), g_owner);  // 07 S7: this service's writes are named in component watches
    const auto* w = static_cast<const KilnWorldApi*>(g_api->service(KilnStr{KILN_WORLD_SERVICE, std::strlen(KILN_WORLD_SERVICE)}, 1));
    g_world_service.store(w, std::memory_order_release);
    register_main();
    // v5: equip runs in a program of its own, an entity program over the player characters: kiln.world only
    equip_register(w && w->header.size >= sizeof(KilnWorldApi) ? w : nullptr);
    gems_register(w && w->header.size >= sizeof(KilnWorldApi) ? w : nullptr);  // gem wave G3: kiln_items_gems
    stations_register(w && w->header.size >= sizeof(KilnWorldApi) ? w : nullptr);  // kiln.stations: kiln_items_stations
    client_stations_register();  // kiln.stations.client: its copy after each client-world step
    client_items_register();     // kiln.items.client: queued moves end with their client world
    basestock_register();        // the live crafting-stock overlay in a client world too (a hosting player's)
    dyes_register();
    gear_register(w && w->header.size >= sizeof(KilnWorldApi) ? w : nullptr);      // v8: kiln_items_gear
    kiln::gate_items_live::ready(g_api, g_owner, &kTable);  // itemState and inventoryState, kinds of the Gate (lane G8)
}

void register_main() {
    if (!E.tx_ok) {
        set_detail("the inventory transaction is not available on this game build");
        return;
    }
    char mode[16] = "auto";
    GetEnvironmentVariableA("KILN_ITEMS_PROGRAM", mode, sizeof mode);  // auto | own | world
    const auto* w = g_world_service.load(std::memory_order_acquire);
    const bool world_ok = w && w->header.size >= sizeof(KilnWorldApi);
    if (std::strcmp(mode, "own") != 0 && world_ok) {
        if (register_with_world(w)) return;
        if (std::strcmp(mode, "world") == 0) {
            set_detail("kiln.world refused the program");
            return;
        }
        LOGW("falling back to own program registration");
    } else if (std::strcmp(mode, "world") == 0) {
        LOGE("KILN_ITEMS_PROGRAM=world but kiln.world is not available");
        set_detail("kiln.world is not available");
        return;
    }
    if (!register_own()) {
        set_detail("the program cannot be registered on this build");
        LOGE("give/take unavailable: the program cannot be registered on this build");
    }
}

}  // namespace

namespace kitems {
void items_log(int level, const char* fmt, ...) {
    char b[768];
    va_list ap;
    va_start(ap, fmt);
    const int n = std::vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    if (g_api && n > 0) g_api->log(g_owner, level, KilnStr{b, static_cast<size_t>(std::min(n, int(sizeof b) - 1))});
}
KilnResult items_item_info(uint32_t id, KilnItemInfo* out) { return t_item_info(id, out); }
const KilnApi* items_api() { return g_api; }
KilnOwner items_owner() { return g_owner; }
uint64_t current_step() { return g_step.load(std::memory_order_relaxed); }
// gather.cpp, on a game thread and under its guard: where an entity stands (CurrentTransform by its field names).
bool items_entity_position(uintptr_t world, uint32_t entity, double out[3]) {
    PtrSize ps{};
    KilnVec3 v{};
    if (!world || !entity ||
        !kiln::gate::functions::world::getComponent::call(g_owner, &ps, reinterpret_cast<void*>(world), kw::kCurrentTransformHash, entity).ok() ||
        !ps.ptr || !kw::transform_position(static_cast<const uint8_t*>(ps.ptr), static_cast<uint32_t>(ps.size), &v))
        return false;
    out[0] = v.x, out[1] = v.y, out[2] = v.z;
    return true;
}
uintptr_t items_server_world() { return g_world.load() ? g_world.load() : g_api->server_world(); }
uint64_t items_next_ticket() { return g_next_ticket.fetch_add(1); }
void items_count_move(bool moved) {
    if (moved) {
        g_commits.fetch_add(1);
        g_moves_done.fetch_add(1);
    } else {
        g_rollbacks.fetch_add(1);
    }
}
}  // namespace kitems

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* api, KilnOwner owner, KilnPluginInfo* info) {
    if (api->abi_version != KILN_ABI_VERSION || api->size < sizeof(KilnApi)) return KILN_ERR_UNAVAILABLE;
    g_api = api;
    g_owner = owner;
    kiln::retire::attach(api, owner, &owner_retiring);
    kiln::gate::functions::bind_from(api);
    info->id = KilnStr{kName, std::strlen(kName)};
    info->version = KilnStr{"6", 1};
    info->on_ready = &on_ready;
    info->on_unload = [](void*) { kiln::retire::shut_down(); };
    resolve();
    sort_workspace_init();  // kiln#258: the game's sort of a backpack past 128 slots
    storage_init();
    selftest_init();
    sets_lab_init();  // v6: the equipment sets' lab switches (kiln/data/kiln.items/sets-*), read once
    KilnHandle h = 0;
    if (!cst("storage.kind", &g_storage_kind)) g_storage_kind = -1;
    api->subscribe_world(owner, &on_world, nullptr, &h);
    if (KilnResult rc = api->subscribe_tick(owner, KILN_TICK_PRE, &on_pre, nullptr, &h); rc != KILN_OK) return rc;
    // Published even when give/take are off on this build: their functions then return KILN_ERR_UNAVAILABLE, and
    // status() says why.
    toolwear::publish(api, owner);  // kiln.toolwear: published also where its hooks are off (status says why)
    fishing_publish();              // kiln.fishing (1.0, kiln#331): published also where fishing.catch_count is off
    gather_publish();               // kiln.gather (1.0, kiln#496): published also where items.gathering is off
    costs::publish(api, owner);     // kiln.item_costs (0.2.0-dev.32): also where costs are off (status says why)
    gems_publish(api, owner);       // kiln.gemcraft: published also where gems.craft is off (status says why)
    stations_publish(api, owner);   // kiln.stations: published also where its features are off (status says why)
    client_stations_publish(api, owner);  // kiln.stations.client: also where it is off (status says why)
    client_items_publish(api, owner);     // kiln.items.client (0.2.0-dev.32.13): also where it is off (status says why)
    client_bases::publish(api, owner);    // kiln.bases.client (1.0): idle until a mod asks
    client_places::publish(api, owner);   // kiln.places.client (1.0): graves and altars, read when a mod asks
    basestock_publish(api, owner);        // kiln.internal.basestock (0.2.0-dev.32.3): also where the overlay is off
    containers::publish(api, owner);      // kiln.internal.containers (1.0): also where filters are off (status says why)
    gear_publish_internal(api, owner);    // kiln.internal.items (live-balance 4c): durability follows the balance rows
    // kiln.items.inventory_kinds (0.2.0-dev.31): its find answers as find_inventories does where reads are off
    api->register_service(owner, KilnStr{KILN_ITEMS_INVENTORY_KINDS_SERVICE, std::strlen(KILN_ITEMS_INVENTORY_KINDS_SERVICE)}, &kKindsTable);
    // kiln.items.received (0.2.0-dev.32.11): published also where the feature is off (listen says UNAVAILABLE, status why)
    api->register_service(owner, KilnStr{KILN_ITEMS_RECEIVED_SERVICE, std::strlen(KILN_ITEMS_RECEIVED_SERVICE)}, &kReceivedTable);
    // kiln.items.layout (0.2.0-dev.32.1, issue 168): published also where layouts are off (status says why)
    api->register_service(owner, KilnStr{KILN_ITEMS_LAYOUT_SERVICE, std::strlen(KILN_ITEMS_LAYOUT_SERVICE)}, &kLayoutTable);
    return api->register_service(owner, KilnStr{KILN_ITEMS_SERVICE, std::strlen(KILN_ITEMS_SERVICE)}, &kTable);
}
#endif  // KILN_ITEMS_IDLE_GATES_ONLY
