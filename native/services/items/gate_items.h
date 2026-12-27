// SPDX-License-Identifier: MIT
// gate: binder itemState inventoryState (the Gate's item- and holder-keyed instance kinds; their game access is kiln.items' own code)
//
// The Gate's itemState and inventoryState binders inside kiln-items.dll (DESIGN 2.2-2.3, lane G8; schema/registry/
// itemState.json, inventoryState.json).
//  - itemState: one item entity, keyed by the entity and its kiln.items stamp (ie:<entity>.<stamp>: a key never names a
//    newer item that took the id). durability, durabilityMax, level, rarity, enhancements are kiln.items gear writes (the
//    serial program kiln_items_gear, tracked writes the game replicates and saves): PENDING, then complete() from the
//    write's result; powerScale / armourScale are kiln.items' per-instance scales (at once); fuel is a kiln.items fuel
//    write; fuelMax, gem, gemLevel, dye, equipped are read-only (read_instances, the record's fields).
//  - inventoryState: one holder (h:<entity>): its slots (a read view) and the game's own inventory actions give, take,
//    move, equip, unequip, rename (G10's Table), each PENDING until kiln.items' program ran it, with a receipt.
// Old APIs (kiln.items give, take, move, equip, rename, gear_write, gear_upgrade, gear_scale, fuel) keep their immediate
// behaviour and tell the Gate (coordinator rule 11-28): value setters note() ONCE under the caller's owner, actions
// Table::noted(). The binder's own requests (gate_items_front.h FromGate) are not told again; the unowned v8 gear_scale
// is told under kiln-items' own owner.
//
// The game access goes through a Backend (production: gate_items_live.cpp; host tests: fakes), so the policy here runs on
// the host against the real Gate core (tests/gate_items_test.cpp).
#pragma once
#include <cstdint>
#include <string>
#include <string_view>
#include <vector>

#include "kiln_api.h"
#include "services/kiln_items.h"
#include "../../core/src/gate_internal.h"
#include "../../core/src/gate_actions.h"

namespace kiln::gate_items {

// ---- keys (pure; any thread) ----
// itemState: "ie:<entity>.<stamp>" (decimal; Kiln.Gate's GateKey.Of(ItemInstanceRef), whose serial is Kiln.Items' stamp in
// the Items place: stamp_of takes it apart); inventoryState: "h:<entity>", or "e:<entity>" (GateKey.Of(EntityId))
bool parse_item(std::string_view text, KilnEntity* entity, uint32_t* stamp);
bool parse_holder(std::string_view text, KilnEntity* entity);
uint32_t stamp_of(uint64_t key_b);

// One gear change as the binder asks it (the Backend turns it into a kiln.items gear write).
struct GearChange {
    KilnEntity entity = 0;
    uint32_t stamp = 0;
    uint32_t flags = 0;            // KILN_ITEMS_GEAR_* (and kDurabilitySet)
    uint8_t available = 0, unlocked = 0;
    uint32_t level = 0;
    int32_t durability_max = 0;
    int32_t durability = 0;        // kDurabilitySet: current durability (0..max)
};
// current durability := GearChange.durability (a tracked write of the item's Durability in kiln_items_gear)
inline constexpr uint32_t kDurabilitySet = 0x00010000u;

// One stack of a holder, for the slots view.
struct SlotRow {
    KilnSlotId slot = 0;
    uint32_t flat = 0;             // the save's slot number (KilnItemsInstance.flat_slot), 0 when not known
    KilnItemId item = 0;
    uint32_t count = 0;
    KilnEntity pide = 0;
    uint32_t stamp = 0;
    bool equipped = false;
};

// What a pending request's done callback hands back (the Backend converts kiln.items' results into it).
struct Done {
    int32_t status = 0;            // KILN_ITEMS_* (gear: KILN_ITEMS_GEAR_*; rename: KILN_ITEMS_RENAME_*)
    bool ok = false;               // the request did what it asked (DONE; PARTIAL for give / move)
    bool dropped = false;          // not run (the world went away)
    std::string message;
    std::string receipt;           // the action's receipt (JSON object)
    KilnContentValue after{};      // a value write's value after
};
using DoneFn = void (*)(void* ctx, const Done& d);

struct Backend {
    void* user = nullptr;
    // tick thread: one item entity's record and gear as kiln.items reads them (false: not that stamped item now)
    bool (*instance)(void* user, KilnEntity e, uint32_t stamp, KilnItemsInstance* out) = nullptr;
    bool (*gear)(void* user, KilnEntity e, uint32_t stamp, KilnItemsGearState* out) = nullptr;
    bool (*scale)(void* user, KilnEntity e, uint32_t stamp, KilnItemsGearScale* out) = nullptr;
    // queued writes (kiln-items' owner): done(ctx, ...) once, on the tick thread in Pre
    KilnResult (*gear_write)(void* user, const GearChange& c, DoneFn done, void* ctx) = nullptr;
    KilnResult (*scale_set)(void* user, const KilnItemsGearScale& s) = nullptr;  // at once
    KilnResult (*fuel_set)(void* user, KilnEntity e, int32_t units, DoneFn done, void* ctx) = nullptr;
    // holders
    KilnResult (*slots)(void* user, KilnEntity holder, std::vector<SlotRow>* out) = nullptr;  // tick thread
    KilnResult (*give)(void* user, const KilnItemsRequestEx& r, DoneFn done, void* ctx) = nullptr;
    KilnResult (*take)(void* user, const KilnItemsRequest& r, DoneFn done, void* ctx) = nullptr;
    // a stack move; expect: the item the slot must still hold (0: whatever it holds)
    KilnResult (*move)(void* user, const KilnItemsMoveRequest& r, KilnItemId expect, DoneFn done, void* ctx) = nullptr;
    KilnResult (*equip)(void* user, const KilnItemsEquipRequest& r, DoneFn done, void* ctx) = nullptr;
    KilnResult (*rename)(void* user, const KilnItemsRenameRequest& r, DoneFn done, void* ctx) = nullptr;
    // item ids: a Kiln id ("game:material_t1_wood_logs") -> the game's item id, and back
    bool (*item_of)(void* user, std::string_view kiln_id, KilnItemId* out) = nullptr;
    bool (*items_read)(void* user) = nullptr;  // false: no item list yet (a world's first moments), so no id resolves
    std::string (*id_of)(void* user, KilnItemId item) = nullptr;
    uint64_t (*step)(void* user) = nullptr;
};

// Registers itemState and inventoryState. service: kiln-items' own owner.
bool start(const KilnGateInternalApi* gate, const KilnGateActionsInternalApi* actions, KilnOwner service, const Backend& b,
           std::string* why);
void stop();
bool started();
// the server world's session ended: the binder's in-flight writes answer DROPPED when kiln.items drops them; its caches go
void session_end();

// ---- front-ends (old APIs, not the binder's own calls): tell the Gate ----
// a gear write / upgrade of `owner` that kiln.items finished: each value it changed note()d ONCE (durability, durability
// max, level, rarity, enhancements), under the owner
void gear_done(KilnOwner owner, const KilnItemsGearResult& r, std::string_view source);
// a scale set of `owner` (before / after of one item)
void scale_done(KilnOwner owner, const KilnItemsGearScale& before, const KilnItemsGearScale& after);
// a fuel write of `owner`: each container it changed (an item entity with its stamp) note()d ONCE
void fuel_done(KilnOwner owner, KilnEntity container, uint32_t stamp, int32_t before, int32_t after);
// an inventory action of `owner` kiln.items ran (give, take, move, equip, unequip, rename): noted, never journaled
enum class Act : uint32_t { Give, Take, Move, Equip, Unequip, Rename };
void action_done(KilnOwner owner, Act a, KilnEntity holder, std::string_view args_json, std::string_view receipt_json,
                 bool ok, std::string_view why, std::string_view source);

// for tests: the handle of a field of either kind (0: none)
uint32_t field(std::string_view registry, std::string_view name);

}  // namespace kiln::gate_items
