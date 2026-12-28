// SPDX-License-Identifier: MIT
// kiln.items: the game side. Function types and layouts of the inventory transaction (svn 1285601; see
// docs/re/items.md), resolved from sigdb/symbols/server.d/items.json. Everything here touches game memory and runs
// under a structured-exception guard (engine.cpp): the functions return false on a fault instead of taking the
// server down. No C++ objects with destructors live in these functions.
#pragma once
#include <cstddef>
#include <cstdint>

#include "kiln_api.h"
#include "moves.h"
#include "recipe_layout.h"
#include "services/kiln_component_changes.h"
#include "services/kiln_items.h"

namespace kitems {

// ---- engine value types (MS x64; returned through an explicit out pointer) ----
struct PtrSize {
    void* ptr;
    uint64_t size;
};
struct Result12 {  // {u8 error; pad; u32 zero; u32 value}
    uint8_t error;
    uint8_t pad[3];
    uint32_t zero;
    uint32_t value;
};
struct OptU32 {
    uint32_t value;
    uint8_t has;
    uint8_t pad[3];
};
struct OptU8 {
    uint8_t value;
    uint8_t has;
};
struct OptF32 {
    float value;
    uint8_t has;
    uint8_t pad[3];
};
static_assert(sizeof(Result12) == 12 && sizeof(OptU32) == 8 && sizeof(OptU8) == 2 && sizeof(OptF32) == 8);

struct AttrRef {  // {u8 error (0 = found); u32 0; const AttributeDesc*}
    uint8_t error;
    uint8_t pad[3];
    uint32_t zero;
    const uint8_t* desc;  // +0 u32 attribute group (= the component's first u32), +0xC u16 index into its values
};

// ---- what the service resolved at boot (all game functions and taps route through kiln.gate.functions) ----
struct Engine {
    RecipeLayout recipe_layout{};  // GiveRecipeResult only; never a shared transaction dependency
    bool recipe_ok = false;        // optional: feature items.recipe (items.recipeApply + content.recipeFind + layout)
    bool wear_ok = false;          // wear.h's facts resolved on an approved build (items.tool_wear_debit)
    // feature items.transfer.sort (EMBER #1): branch target for items/SortTake skip, frame offsets (from rbp) of its
    // transaction and page array, and the program context word holding PlayerInput (r14 + sort_input; target at + sort_target)
    uintptr_t sort_take_next = 0;
    int64_t sort_tx = 0, sort_pages = 0, sort_input = 0, sort_target = 0;
    bool sort_ok = false;
    bool give_equip_ok = false;
    // feature items.give_equip.instance_ammo (#139): instance-backed Arrow/Spell/FishingBait (eternal spells) given in
    // place. Needs give_equip_ok, items.equipLocationKind and the in-place equip/unequip/commit probes.
    bool give_equip_instance_ammo_ok = false;
    // #186: Equip(..., KILN_ITEMS_EQUIP_IN_PLACE) selects kind-4 items in place using items.selectEquipment and items.equipLocationKind.
    bool equip_in_place_ok = false;
    // feature items.equip_sets (v6): the commit's own rollback conditions, captured from InventoryCommit's first bytes
    // (sigdb @items/CommitGuards): flags byte (bit 0x40 = roll back), the InventoryEmptyState accessor's slot, the touched
    // inventories' count. A set refuses before the commit when either would make the commit roll back by itself.
    int64_t tx_guard_flags = 0, tx_empty_state = 0, tx_touched_count = 0;
    bool commit_guards_ok = false; // chest moves and equipment sets both need the commit's two rollback tests
    // 0.2.0-dev.32.11, items received and moves like a pickup (docs/re/items.md section 25): the op record's fields and the
    // kinds the commit's event step (items/CommitEvents) counts, the transaction's flags byte, pickup bit, source word and
    // knowledge-queue word. received_ok: feature items.received (kiln.items.received, received.cpp); pickup_move_ok:
    // feature items.move.pickup with moves (KILN_ITEMS_MOVE_AS_PICKUP).
    int64_t op_type = 0, op_item = 0, op_amount = 0, op_pide = 0, op_stride = 0;
    // Since 0.2.0-dev.32.15: transaction readers use the initializer's copied accessor locations (tx_layout_ok: a
    // missing or out-of-bounds capture holds items.transaction before any of these reads) and op-list readers the
    // captured op record with the removal record's emptied-slot byte (op_layout_ok: a missing or out-of-bounds capture
    // refuses only Kiln's gives, takes, recipes, equipment gives, gem forge actions, gear upgrade payments and station
    // fills).
    int64_t tx_attributes = 0, tx_owner = 0, tx_slot_selection = 0, op_emptied = 0;
    bool tx_layout_ok = false, op_layout_ok = false;
    uint8_t op_put_moved = 0, op_take_moved = 0, op_take = 0;
    uint8_t op_destroy = 0;     // a whole stack thrown away (1.0.0, listen_contents)
    bool contents_ok = false;   // kiln.items.received v4 (feature items.contents)
    int64_t tx_flags = 0, tx_source = 0, tx_knowledge = 0;
    uint8_t tx_pickup = 0;
    bool received_ok = false;
    bool pickup_move_ok = false;

    int64_t world_storage = 0;      // world -> entity storage
    int64_t tx_size = 0;            // InventoryTx bytes (result flags + 8, rounded to 16)
    int64_t tx_ops = 0;             // tx: op array {ptr, count} (0x34-byte records)
    int64_t tx_operator = 0;        // tx: operator entity (from setup + setup_operator)
    int64_t setup_operator = 0;     // setup block: operator entity
    int64_t item_flags = 0;         // ItemInfo: ItemFlag bits (bit 1 HasPIDE)
    int64_t item_max_stack = 0;     // ItemInfo: u16 maxStackSize
    int64_t setup_initialized = 0;  // InventorySetup: u8 isInitialized
    int64_t registry_items = 0;     // ItemRegistry: HashMap<ItemId, ItemInfo*>
    int64_t registry_components = 0;// ECS registry: HashMap<qualifiedHash, u16 type index>
    int64_t storage_entities = 0;   // entity storage: HashMap<EntityId, record*>
    int64_t hmap_bits = 0, hmap_capacity = 0, hmap_keys = 0, hmap_values = 0, hmap_count = 0;
    int64_t program_count = 0;      // world: u16 registered programs
    int64_t strings_bitmap = 0;     // CustomPlayerStringsSystem: its HashMap's bitmap pointer (the map starts hmap_bits before it)
    // feature items.rename (v9): the string table's record count, the insert's fixed limit, its record pool's capacity
    int64_t strings_used = 0, strings_limit = 0, strings_pool_cap = 0;
    int64_t storage_next_id = 0;    // feature items.instances: entity storage: the u32 counter new entity ids come from
    // feature items.instances: the attribute ids the save record builder reads (durability, fuel, level)
    uint32_t attr_durability = 0, attr_durability_max = 0, attr_fuel = 0, attr_fuel_max = 0, attr_level = 0;

    bool tx_ok = false;       // give/take symbols and constants
    bool program_ok = false;  // own program registration (fallback when kiln.world is absent)
    bool read_ok = false;     // GetComponent
    bool catalog_ok = false;
    bool scan_ok = false;     // own entity-map scan
    bool fuel_ok = false;     // tracked Fuel writes (needs tx_ok's accessors too)
    bool move_ok = false;     // feature items.move: moves by the game's slot transfer, inside the program
    bool transfer_ok = false; // feature items.transfer: the quick-stack / move-all hooks can be installed
    bool names_ok = false;    // feature items.names: container names
    bool rename_ok = false;   // feature items.rename (v9): renaming a container through the game's rename
    bool has_set_string = false;     // cached once at resolve(): items/set_string resolved
    bool has_add_component = false;  // cached once at resolve(): items/AddComponent resolved
    bool has_write_tick = false;     // cached once at resolve(): items/WriteComponentTick resolved
    bool instances_ok = false;  // feature items.instances: stamps, locations, records (v4)
    bool equip_ok = false;      // feature items.equip: the game's equip / unequip resolved (v5; also needs kiln.world)
    bool sets_ok = false;       // feature items.equip_sets: equip plus the commit's guards (v6; also needs kiln.decisions)
};
extern Engine E;
// Validates feature/flag consistency after resolve().
void gate_features();

// ---- fixed layouts (types.json + disassembly of this build; see docs/re/items.md) ----
constexpr uint32_t kSetupBlock = 0xF0;  // InventoryTx setup block (InventoryTx_init copies it)
constexpr uint32_t kInventorySize = 96; // 8 x ItemStack {u32 id; u32 count; u32 pide}
constexpr uint32_t kSetupSize = 84;     // InventorySetup
constexpr uint32_t kSetupFlags = 0x50;  // InventorySetup: u8 flags (bit 0 a player's, bit 1 an NPC's inventory)
constexpr uint32_t kItemStateSize = 20; // ItemState (on a pide)
constexpr uint32_t kMaxPlayer = 1023;

// Component hashes: FNV-1a-32 of "keen::ecs::<name>".
constexpr uint32_t kHashInventory = 0xb19528a9u;
constexpr uint32_t kHashInventorySetup = 0xc24df82au;
constexpr uint32_t kHashItemState = 0x3a2fac75u;
constexpr uint32_t kHashWeaponGemSlot = 0x84ba9b52u;  // keen::ecs::WeaponGemSlot {ItemStack weaponGem} (12 bytes)
constexpr uint32_t kHashFuel = 0x04182abbu;
// Attribute ids: FNV-1a of the attribute's GUID (docs/re/items.md section 11).
constexpr uint32_t kAttrFuel = 0x05b0bf75u;
constexpr uint32_t kAttrFuelMax = 0xa00e2601u;

// The program's other-entity accessors, in the order of this enum (not the iterator's order: the service matches
// accessors to names by their component type index).
enum Acc : int { A_FUEL, A_INVENTORY, A_EMPTY, A_SETUP, A_ITEMSTATE, A_OWNER, A_SLOTSEL, A_COUNT };
extern const char* const kAccNames[A_COUNT];
extern const uint32_t kAccHashes[A_COUNT];

// Only Fuel is optional in access_from_tx. The Quick Stack Station and the player's quick stack and move all leave
// setup +0x70 zero. InventoryTxInit copies that zero to tx[7] (docs/re/items.md section 13). Neither the transfer
// hooks nor craft payments read Fuel. Check acc[A_FUEL] before using it elsewhere.
constexpr bool tx_accessor_optional(int i) { return i == A_FUEL; }

// What one program update hands the transaction code.
struct Access {
    void* ctx = nullptr;      // ProgramContext*
    void* job = nullptr;      // *ctx
    void* storage = nullptr;  // job -> entity storage
    void* balancing = nullptr;
    void* items = nullptr;    // g38_items::ItemRegistry
    void* attributes = nullptr;
    void* knowledge = nullptr;  // KnowledgeTriggerQueue (optional)
    void* recipes = nullptr;    // g38_items::RecipeRegistry (only for KILN_ITEMS_RECIPE)
    uint64_t acc[A_COUNT] = {};
    void* ev_pickup = nullptr;
    void* ev_full = nullptr;
    // kiln.items' program only (0.2.0-dev.32.11, gem-slot-replace): its other-read accessor of WeaponGemSlot, checked
    // against the world's component map; 0 elsewhere (another program, the game's own transaction, kiln.items' own
    // registration), where a declared replacement of gear with a gem slot is refused as unreadable
    uint64_t socket = 0;
};

// One queued request as the program sees it.
struct Job {
    bool take = false;
    KilnItemsRequest r{};
    uint32_t dye = 0;          // v7 KILN_ITEMS_DYE (from KilnItemsRequestEx)
    float durability = 1.0f;   // v7 KILN_ITEMS_DURABILITY
    uint32_t old_item = 0;     // KILN_ITEMS_REPLACE_LINKED (KilnItemsReplaceRequest, 0.2.0-dev.32.11): the item replaced
    uint32_t old_stamp = 0;    //   and the stamp its item entity (r.pide) must have; a take with KILN_ITEMS_TAKE_CHECKED
                               //   (KilnItemsCheckedTakeRequest.stamp, checked-take): the same for the item it takes
    uint32_t old_socket = 0;   //   and the gem slot the caller saw on it (KILN_ITEMS_REPLACE_SOCKET_*)
    uint32_t old_count = 0;    // KILN_ITEMS_REPLACE_STACK (KilnItemsStackReplaceRequest, 1.0, GitHub #416): the whole count
                               //   of the stack replaced (old_item names its item)
    uint64_t mark = 0;         // a take with KILN_ITEMS_TAKE_UNMOVED (KilnItemsUnmovedTakeRequest.mark, 0.2.0-dev.32.12,
                               //   take-unchanged): the move mark the item entity (r.pide) must still have
};

// A Fuel request (set / add / fill) or one keep-full entry, as the program sees it.
struct FuelJob {
    KilnItemsFuelRequest r{};
};

// ---- guarded game calls (engine.cpp). Each returns false on a fault (code = exception code). ----

// Checks the iterator of one program update: singletons, accessor type indices against the world's component map,
// event-sender slots. `acc_slots` are the iterator indices of the 7 other-entity accessors (any order).
// Fills `a` on success; on a failed check writes the reason to why[160] and returns ok=false.
bool verify_access(const uint64_t* it, const int* singleton_slots, const int* acc_slots, const int* event_slots,
                   void* ctx, Access* a, bool* ok, char* why, unsigned long* code);

// With the equipment program's current player entity; owns fault cleanup and never rolls back after commit starts.
bool run_give_equip(const Access& a, const KilnItemsGiveEquipRequest& r, uint8_t* tx, KilnItemsEquipResult* result, unsigned long* code);

// KILN_ITEMS_REPLACE_LINKED (0.2.0-dev.32.11): the request is a whole KilnItemsReplaceRequest naming the old item (slot,
// item entity, item, a stamp, the gem slot seen: KILN_ITEMS_REPLACE_SOCKET_NONE or _EMPTY), with no RECIPE or REPLACE and
// its reserved words 0. submit's check; tested on the host.
bool replace_linked_request_valid(const KilnItemsRequest* r);
// KILN_ITEMS_REPLACE_STACK (1.0, GitHub #416): the request is a whole KilnItemsStackReplaceRequest naming the stack replaced
// (slot, old_item, old_count 1..100000, pide 0), with no RECIPE, REPLACE or REPLACE_LINKED and its reserved words 0.
// submit's check; tested on the host.
bool replace_stack_request_valid(const KilnItemsRequest* r);
// KILN_ITEMS_TAKE_CHECKED (0.2.0-dev.32.11, checked-take): with EXACT_SLOT and a slot; the request is a plain
// KilnItemsRequest or a whole KilnItemsCheckedTakeRequest (reserved 0; a stamp only with a pide). With
// KILN_ITEMS_TAKE_UNMOVED (0.2.0-dev.32.12, take-unchanged) a whole KilnItemsUnmovedTakeRequest with a pide and a mark
// not 0; a mark without the flag is refused. submit's check; tested on the host.
bool checked_take_request_valid(const KilnItemsRequest* r);
// gem-slot-replace: `accessor` (kiln.items' program's other-read slot of WeaponGemSlot) when its component type index is
// the world's WeaponGemSlot (the registry of a.storage), else 0 (a declared replacement of gear with a gem slot is then
// refused as unreadable). Not guarded: call inside the program update's guard.
uint64_t socket_accessor(const Access& a, uint64_t accessor);

// Runs one give / take inside the program update. tx: E.tx_size bytes, 16-aligned.
bool run_job(const Access& a, const Job& job, uint8_t* tx, KilnItemsResult* res, unsigned long* code);
// After a fault inside run_job: best-effort rollback + free (guarded).
void abandon_tx(uint8_t* tx);

// The op list of a transaction (tx + items/tx.ops: the records and their count). Not guarded.
void tx_op_list(const uint8_t* tx, const uint8_t** ops, uint64_t* count);
// Whether InventoryCommit would roll `tx` back by itself (@items/CommitGuards: the rollback bit, or touched inventories
// without an InventoryEmptyState accessor). Not guarded.
bool commit_rolls_back(const uint8_t* tx);

// Runs one Fuel request inside the program update: tracked writes (WriteOther + AttrChanged), only where the value
// changes. res->changes lists what changed (up to KILN_ITEMS_MAX_FUEL_CHANGES).
bool run_fuel(const Access& a, const FuelJob& job, KilnItemsFuelResult* res, unsigned long* code);

// Tick thread: an entity's Fuel through GetComponent (no write). found=false: it has none.
bool read_fuel(uintptr_t world, void* attributes, KilnEntity entity, int32_t* current, int32_t* max, bool* found,
               unsigned long* code);

// Tick thread, no world job running: reads through GetComponent.
struct ReadOut {
    KilnItemsInventory info;
    KilnItemsSlot* slots;
    uint32_t capacity;
    uint32_t written;
    bool found;
    // set by the caller: leave the stamp table alone (slot.reserved stays 0). kiln.stations.client reads the client world,
    // whose item entities the server-world stamp table must not learn (review 31.13).
    bool no_stamp = false;
    // A linked page or setup was unreadable or did not fit the walk. Internal callers may still inspect partial data.
    bool incomplete = false;
};
bool read_inventory(uintptr_t world, void* registry, KilnEntity entity, ReadOut* out, unsigned long* code);
// Entity-map scan. ids: capacity entries; *total = matches.
bool scan_inventories(uintptr_t world, uint32_t flags, KilnEntity* ids, uint32_t capacity, uint32_t* total,
                      unsigned long* code);
// Inventory filter for one entity (used with kiln.world's find).
bool inventory_matches(uintptr_t world, KilnEntity e, uint32_t flags, bool* match, unsigned long* code);
// InventorySetup.inventoryFlags of one entity (kiln.items.inventory_kinds); false: no setup, or a fault.
bool inventory_setup_flags(uintptr_t world, KilnEntity e, uint8_t* flags);

// Catalog rows copied out of the item registry.
struct RawItem {
    KilnItemId id;
    uint8_t guid[16];
    uint16_t max_stack;
    uint8_t category, rarity, equip_slot, gear;
    uint8_t item_class;  // KilnItemInfo.item_class
    uint32_t item_flags, level_min, level_max;
    uint32_t guid_id;  // GuidToItemId(guid): must equal id
    uint16_t name_len;
    char name[118];
};
// Count of the registry's items (0 when it looks wrong).
bool registry_count(void* registry, uint32_t* count, unsigned long* code);
bool copy_registry(void* registry, RawItem* rows, uint32_t capacity, uint32_t* written, unsigned long* code);

// Own program registration (no kiln.world): validates the component names, then RegisterProgram.
bool register_program(uintptr_t world, void* desc, int* outcome, char* why, unsigned long* code);

// ---- moves (v3) ----
constexpr uint32_t kHashSlotSelection = 0x34bc3e2fu;
constexpr uint32_t kHashCustomPlayerString = 0x0e699564u;  // keen::ecs::CustomPlayerString: {u64 string id}, 0 = no name

// The 8-slot inventories of an entity with their stacks, in link order (Virtual links expanded), read through the
// accessors of `a` (the program's, or a game transaction's: access_from_tx).
struct PageSet {
    Page p[KILN_ITEMS_MAX_INVENTORIES];
    uint32_t n = 0;
    uint8_t cat[KILN_ITEMS_MAX_INVENTORIES] = {};  // each page's InventoryCategory (its link's; Virtual links expanded)
    uint8_t flags = 0;                             // the root InventorySetup's flags (bit 0 a player's, bit 1 an NPC's)
};
bool read_pages(const Access& a, KilnEntity e, PageSet* out, bool* initialized);
// Upgrades (v8, package P3, gear.cpp): opens a transaction of ours on `tx` (E.tx_size bytes, 16-aligned) with the
// accessors of `a` and `entity` as its operator, no flags (the caller commits or rolls back, then frees its arrays);
// and whether every op queued on it takes a plain stack (op 1 without an item entity). Not guarded: call them inside
// the caller's structured-exception guard.
bool tx_begin(const Access& a, KilnEntity entity, uint8_t* tx, bool* faulted = nullptr);
bool tx_takes_plain_only(const uint8_t* tx);
// InventorySetup's flags byte (kSetupFlags) through the accessors of `a`. False: no setup (or a fault).
bool setup_flags(const Access& a, KilnEntity e, uint8_t* flags);

// A player's own stacks, from the entity's SlotSelection: whether it is a player at all (an action-bar page is set), the
// two action-bar pages, and the equipped slots plus the item in hand (each a slot id).
struct PlayerGuard {
    bool is_player = false;
    uint32_t actionbar[2] = {0, 0};
    uint64_t protect[24];
    uint32_t protect_n = 0;
    bool protects(uint64_t slot) const {
        for (uint32_t i = 0; i < protect_n; ++i)
            if (protect[i] == slot) return true;
        return false;
    }
};
void player_guard(const Access& a, KilnEntity e, PlayerGuard* g);

// Moves `count` items (0 = all) of the stack in `slot` of `from` into `to` through the game's slot transfer in the
// transaction `tx` (the caller owns it: program side, a transaction of ours; hook side, the game's own). Never takes
// a player's equipped or held stack unless `allow_equipped`, never fills a player's action bar unless `actionbar`.
// Into a person (a player or an NPC) it lands only where choose_destination (moves.h) allows: the Generic pages, the
// worn backpack's included, or a named `to_slot` the item may enter (issue #109).
// Returns the items moved; *status is KILN_ITEMS_DONE, PARTIAL, NO_ROOM, NOT_ENOUGH, SLOT_CHANGED or REFUSED, *error the
// game's error code of the last failing transfer, why a reason in words. Part of a stack goes by the game's custom-amount
// call, one per destination slot; on a build without it, one item per call, which one transaction allows 128 times.
struct MoveOutcome {
    int32_t status = KILN_ITEMS_DONE;
    uint32_t error = 0;
    char why[96] = "";
    uint64_t named = 0;  // the caller's to_slot when choose_destination accepted it and something went there
};

// The destination rules for a stack of the item `info` (an ItemInfo, or null) moving into `to`, whose pages are `tp`
// (moves.h DestRules): a person or not, the action bars, SlotSelection.equipment. Not guarded.
void dest_rules_for(const Access& a, KilnEntity to, const PageSet& tp, bool actionbar, const uint8_t* info, DestRules* r);
uint32_t move_stack_in(const Access& a, void* tx, KilnEntity from, uint64_t slot, KilnEntity to, uint32_t count,
                       uint64_t to_slot, bool allow_equipped, bool actionbar, MoveOutcome* out, uint32_t rule_kind = 0);

// The slots of an entity's inventories as KilnItemsSlot rows (what a transfer handler's `read` returns).
uint32_t read_slots(const Access& a, KilnEntity e, KilnItemsSlot* out, uint32_t capacity);

// Build Access from the transaction words (docs/re/items.md section 3). Check their types against the world's
// component map on each call. A missing Fuel stays zero. A wrong type, including Fuel, fails the check.
bool access_from_tx(void* tx, Access* a);
// The same with why it did not hold (xfer_logic.h TxCheck): another world's transaction (a hosting client's prediction
// or client world runs the player's transfer too) is no broken layout (EMBER #1).
struct TxWhy;
bool access_from_tx(void* tx, Access* a, TxWhy* why);
// GitHub #147: the reads of a server-world transaction whose program declares no Fuel (interaction_attempt's lock
// payment): ctx, items and the InventorySetup / Inventory accessors, checked against the registry, the server world only.
// The other accessors are copied as the transaction holds them (0 when it has none). For read_pages / setup_flags only.
bool access_from_tx_reads(void* tx, Access* a);
bool access_from_tx_reads(void* tx, Access* a, TxWhy* why);  // with why it did not hold (the game's sort: EMBER #1)

// Runs a move request inside the program update: validates, builds a transaction, moves, commits (or rolls back for
// a dry run), and fills the result including the ledger. Guarded: false on a fault.
struct MoveJob {
    KilnItemsMoveRequest r{};
    KilnItemsSlotWitness source{}, destination{};
    KilnItemsChestWitness chest{};
};
int32_t check_chest_move(const KilnItemsChestWitness& witness, KilnEntity chest, const char** why);
bool run_move(const Access& a, const MoveJob& job, uint8_t* tx, KilnItemsMoveResult* res, unsigned long* code);

// ---- kiln.component_changes (since 0.2.0-dev.29, chapter 07 S7) ----
// A job of this service may change Inventory (give, take, recipes, moves, equipment, sets), Fuel (water) and
// SlotSelection of the entities it names and of their inventory trees. While anything is watched
// (kiln_component_watching), NoteLease::begin walks those trees (link ids only, no copy) and asks the service's filter
// (kiln_component_watched) for each entity and component; only those it may watch are copied, into a note lent from a
// small pool (no allocation once the pool has its notes; none at all when nothing the job touches is watched).
// NoteLease::end compares them after the job; each one that changed is told to kiln.component_changes as kiln.items'
// write. Guarded (a fault copies or tells nothing). An accessor the program does not have is skipped.
struct WatchNote {
    struct Item {
        KilnEntity entity;
        uint32_t index, size;  // component index (kiln_component_changes.h), bytes
        uint8_t bytes[256];
    };
    static constexpr uint32_t kMax = 600;  // two holders' trees: SlotSelection, Fuel, 32 x (Inventory + 8 item entities)
    uint32_t count = 0;
    Item items[kMax];
};
// on_ready: the table (null: kiln-decisions.dll is not loaded) and the service's owner.
void note_setup(const KilnComponentChangesApiV1* table, KilnOwner owner);
// Whether a job should be noted now (anything watched). Any thread, lock-free.
bool note_wanted();
class NoteLease {
public:
    NoteLease() = default;
    NoteLease(const NoteLease&) = delete;
    NoteLease& operator=(const NoteLease&) = delete;
    ~NoteLease();
    // Before the job: the watched components of the holders' trees (none copied when none is watched).
    void begin(const Access& a, const KilnEntity* holders, uint32_t n);
    // After the job: what changed is told.
    void end(const Access& a);
    explicit operator bool() const { return note_ != nullptr && note_->count != 0; }
    // test and lab: how many components begin copied
    uint32_t copied() const { return note_ ? note_->count : 0; }

private:
    friend void note_add(const Access& a, uint32_t index, KilnEntity e, NoteLease* lease);
    WatchNote* note_ = nullptr;
    int slot_ = -1;  // the pool's slot, -1 for a note of its own (the pool was busy)
};
// The pool's notes made so far and the notes made outside it (lab counters).
void note_pool_stats(uint32_t* pooled, uint64_t* extra);

// ---- equipment sets (v6, setexec.cpp) ----
namespace sets {
struct SetJob;
struct SetOutcome;
}  // namespace sets
// Runs one set inside kiln_items_equip's update of `player` (the program's accessors in `a`, its transaction buffer
// `tx`): the snapshot checked again, the plan, one transaction and its terminal state (setexec.h). Every game call is
// guarded; a fault ends it with out->engine_fault set.
void set_run(const Access& a, KilnEntity player, uint8_t* tx, const sets::SetJob& job, sets::SetOutcome* out);

}  // namespace kitems
