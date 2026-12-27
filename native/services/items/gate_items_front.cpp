// SPDX-License-Identifier: MIT
// gate: binder itemState inventoryState (kiln.items' old API front-ends, gate_items_front.h)
#include "../owner_retire.h"
#include "gate_items_front.h"

#include <algorithm>
#include <string>

#include "equip.h"
#include "gate_items.h"
#include "gear.h"
#include "instances.h"
#include "nlohmann/json.hpp"
#include "rename.h"
#include "scale.h"

namespace kiln::gate_items_front {
namespace {

using json = nlohmann::json;
namespace gi = kiln::gate_items;

thread_local int t_from_gate = 0;

const char* status_name(int32_t s) {
    switch (s) {
        case KILN_ITEMS_DONE: return "done";
        case KILN_ITEMS_PARTIAL: return "partial";
        case KILN_ITEMS_NO_ROOM: return "noRoom";
        case KILN_ITEMS_NOT_ENOUGH: return "notEnough";
        case KILN_ITEMS_NO_INVENTORY: return "noInventory";
        case KILN_ITEMS_UNKNOWN_ITEM: return "unknownItem";
        case KILN_ITEMS_SLOT_CHANGED: return "slotChanged";
        case KILN_ITEMS_REFUSED: return "refused";
        case KILN_ITEMS_UNAVAILABLE: return "unavailable";
        case KILN_ITEMS_DROPPED: return "dropped";
        case KILN_ITEMS_GEM_SOCKETED: return "gemSocketed";  // a checked take (0.2.0-dev.32.11)
        default: return "?";
    }
}

template <typename Fn>
struct Shim {
    KilnOwner owner = 0;
    Fn done = nullptr;
    void* user = nullptr;
    std::string args;
    uint32_t flags = 0;
    bool caller_pending = done != nullptr;
};
template <typename Fn, typename Result>
void finish(Shim<Fn>* s, const Result* r) {
    const Fn done = s->caller_pending && !kiln::retire::gone(s->owner) ? s->done : nullptr;
    void* user = s->user;
    delete s;
    if (done) done(r, user);
}

}  // namespace

FromGate::FromGate() { ++t_from_gate; }
FromGate::~FromGate() { --t_from_gate; }
bool from_gate() { return t_from_gate > 0; }

// ---- give / take ----
namespace {
using GiveShim = Shim<KilnItemsDoneFn>;
void KILN_CALL give_done(const KilnItemsResult* r, void* user) {
    auto* s = static_cast<GiveShim*>(user);
    const bool take = (s->flags & 1u) != 0;
    const bool ok = r->status == KILN_ITEMS_DONE || r->status == KILN_ITEMS_PARTIAL;
    const bool dry = (r->flags & KILN_ITEMS_DRY_RUN) != 0;
    if (!dry) {
        json rc = {{"status", status_name(r->status)}, {take ? "taken" : "given", r->done}, {"requested", r->requested}};
        gi::action_done(s->owner, take ? gi::Act::Take : gi::Act::Give, r->entity, s->args, rc.dump(), ok, r->message,
                        take ? "Items.Take" : "Items.Give");
    }
    finish(s, r);
}
}  // namespace

KilnResult give(bool take, KilnOwner owner, const KilnItemsRequest* r, KilnItemsDoneFn done, void* user, uint64_t* out, SubmitFn submit) {
    if (from_gate() || !gi::started() || !r || r->size < sizeof *r || owner == 0) return submit(take, owner, r, done, user, out, nullptr);
    auto* s = new GiveShim{owner, done, user, {}, take ? 1u : 0u};
    json a = {{"itemId", r->item}, {"count", r->count}};
    if (r->slot) a["slot"] = r->slot;
    if (r->flags & KILN_ITEMS_LEVEL) a["level"] = r->level;
    if (r->flags & KILN_ITEMS_RARITY) a["rarity"] = r->rarity;
    s->args = a.dump();
    const KilnResult rc = submit(take, owner, r, &give_done, s, out, &s->caller_pending);
    if (rc != KILN_OK) delete s;
    return rc;
}

// ---- move ----
namespace {
using MoveShim = Shim<KilnItemsMoveDoneFn>;
void KILN_CALL move_done(const KilnItemsMoveResult* r, void* user) {
    auto* s = static_cast<MoveShim*>(user);
    if (!(r->flags & KILN_ITEMS_MOVE_DRY_RUN)) {
        const bool ok = r->status == KILN_ITEMS_DONE || r->status == KILN_ITEMS_PARTIAL;
        json rc = {{"status", status_name(r->status)}, {"moved", r->done}};
        gi::action_done(s->owner, gi::Act::Move, r->from, s->args, rc.dump(), ok, r->message, "Items.Move");
    }
    finish(s, r);
}
}  // namespace

KilnResult move(KilnOwner owner, const KilnItemsMoveRequest* r, KilnItemsMoveDoneFn done, void* user, uint64_t* out, MoveFn submit) {
    if (from_gate() || !gi::started() || !r || r->size < sizeof *r || owner == 0) return submit(owner, r, done, user, out, nullptr);
    auto* s = new MoveShim{owner, done, user, {}, 0};
    s->args = json{{"kind", r->kind}, {"from", r->slot}, {"to", r->to}, {"toSlot", r->to_slot}, {"count", r->count}}.dump();
    const KilnResult rc = submit(owner, r, &move_done, s, out, &s->caller_pending);
    if (rc != KILN_OK) delete s;
    return rc;
}

// ---- equip, give_equip ----
namespace {
using EquipShim = Shim<KilnItemsEquipDoneFn>;
void KILN_CALL equip_done(const KilnItemsEquipResult* r, void* user) {
    auto* s = static_cast<EquipShim*>(user);
    if (!(r->flags & KILN_ITEMS_EQUIP_DRY_RUN)) {
        const bool off = (s->flags & 1u) != 0;
        json rc = {{"status", status_name(r->status)}};
        gi::action_done(s->owner, off ? gi::Act::Unequip : gi::Act::Equip, r->player, s->args, rc.dump(), r->status == KILN_ITEMS_DONE,
                        r->message, (s->flags & 2u) ? "Items.GiveEquip" : off ? "Items.Unequip" : "Items.Equip");
    }
    finish(s, r);
}
}  // namespace

KilnResult equip(KilnOwner owner, const KilnItemsEquipRequest* r, KilnItemsEquipDoneFn done, void* user, uint64_t* out) {
    if (from_gate() || !gi::started() || !r || r->size < sizeof *r || owner == 0) return kitems::equip_submit(owner, r, done, user, out);
    const bool off = (r->flags & KILN_ITEMS_EQUIP_UNEQUIP) != 0;
    auto* s = new EquipShim{owner, done, user, {}, off ? 1u : 0u};
    s->args = off ? json{{"equipmentSlot", r->equipment_slot}}.dump() : json{{"slot", r->slot}, {"equipmentSlot", r->equipment_slot}}.dump();
    const KilnResult rc = kitems::equip_submit(owner, r, &equip_done, s, out, &s->caller_pending);
    if (rc != KILN_OK) delete s;
    return rc;
}

KilnResult give_equip(KilnOwner owner, const KilnItemsGiveEquipRequest* r, KilnItemsEquipDoneFn done, void* user, uint64_t* out) {
    if (from_gate() || !gi::started() || !r || r->size < sizeof *r || owner == 0) return kitems::give_equip_submit(owner, r, done, user, out);
    auto* s = new EquipShim{owner, done, user, {}, 2u};
    s->args = json{{"itemId", r->item}, {"count", r->count}, {"equipmentSlot", r->equipment_slot}}.dump();
    const KilnResult rc = kitems::give_equip_submit(owner, r, &equip_done, s, out, &s->caller_pending);
    if (rc != KILN_OK) delete s;
    return rc;
}

// ---- rename ----
namespace {
using RenameShim = Shim<KilnItemsRenameDoneFn>;
void KILN_CALL rename_done(const KilnItemsRenameResult* r, void* user) {
    auto* s = static_cast<RenameShim*>(user);
    json rc = {{"status", r->status == KILN_ITEMS_RENAME_DONE ? "done" : "refused"}, {"changed", r->changed != 0}};
    gi::action_done(s->owner, gi::Act::Rename, r->entity, s->args, rc.dump(), r->status == KILN_ITEMS_RENAME_DONE, r->message,
                    "Items.RenameContainer");
    finish(s, r);
}
}  // namespace

KilnResult rename(KilnOwner owner, const KilnItemsRenameRequest* r, KilnItemsRenameDoneFn done, void* user, uint64_t* out,
                  KilnItemsRenameResult* refusal) {
    if (from_gate() || !gi::started() || !r || r->size < sizeof *r || owner == 0) return kitems::rename_submit(owner, r, done, user, out, refusal);
    auto* s = new RenameShim{owner, done, user, {}, 0};
    s->args = json{{"text", std::string(r->text, std::min<uint32_t>(r->len, KILN_ITEMS_NAME_CAPACITY))}}.dump(-1, ' ', false, json::error_handler_t::replace);
    uint64_t t = 0;
    const KilnResult rc = kitems::rename_submit(owner, r, &rename_done, s, &t, refusal, &s->caller_pending);
    if (rc != KILN_OK || t == 0) delete s;
    if (out) *out = t;
    return rc;
}

// ---- gear writes and upgrades: values, note()d ONCE ----
namespace {
using GearShim = Shim<KilnItemsGearDoneFn>;
void KILN_CALL gear_done(const KilnItemsGearResult* r, void* user) {
    auto* s = static_cast<GearShim*>(user);
    gi::gear_done(s->owner, *r, "Items.GearWrite");
    finish(s, r);
}
using UpgradeShim = Shim<KilnItemsUpgradeDoneFn>;
void KILN_CALL upgrade_done(const KilnItemsUpgradeResult* r, void* user) {
    auto* s = static_cast<UpgradeShim*>(user);
    if (!(r->flags & KILN_ITEMS_UPGRADE_DRY_RUN) && r->status == KILN_ITEMS_GEAR_DONE) gi::gear_done(s->owner, r->gear, "Items.GearUpgrade");
    finish(s, r);
}
}  // namespace

KilnResult gear_write(KilnOwner owner, const KilnItemsGearRequest* r, KilnItemsGearDoneFn done, void* user, uint64_t* out) {
    if (from_gate() || !gi::started() || !r || owner == 0) return kitems::gear_write(owner, r, done, user, out);
    auto* s = new GearShim{owner, done, user, {}, 0};
    const KilnResult rc = kitems::gear_write(owner, r, &gear_done, s, out, &s->caller_pending);
    if (rc != KILN_OK) delete s;
    return rc;
}

KilnResult gear_upgrade(KilnOwner owner, const KilnItemsUpgradeRequest* r, KilnItemsUpgradeDoneFn done, void* user, uint64_t* out) {
    if (from_gate() || !gi::started() || !r || owner == 0) return kitems::gear_upgrade(owner, r, done, user, out);
    auto* s = new UpgradeShim{owner, done, user, {}, 0};
    const KilnResult rc = kitems::gear_upgrade(owner, r, &upgrade_done, s, out, &s->caller_pending);
    if (rc != KILN_OK) delete s;
    return rc;
}

// ---- fuel: each container's value, note()d ONCE ----
namespace {
using FuelShim = Shim<KilnItemsFuelDoneFn>;
void KILN_CALL fuel_done(const KilnItemsFuelResult* r, void* user) {
    auto* s = static_cast<FuelShim*>(user);
    if (!(r->flags & KILN_ITEMS_FUEL_DRY_RUN) && r->status == KILN_ITEMS_DONE)
        for (uint32_t i = 0; i < r->change_count && i < KILN_ITEMS_MAX_FUEL_CHANGES; ++i) {
            const KilnItemsFuelChange& c = r->changes[i];
            if (const uint32_t stamp = kitems::stamps().peek(c.container)) gi::fuel_done(s->owner, c.container, stamp, c.before, c.after);
        }
    finish(s, r);
}
}  // namespace

KilnResult fuel(KilnOwner owner, const KilnItemsFuelRequest* r, KilnItemsFuelDoneFn done, void* user, uint64_t* out, FuelFn submit) {
    if (from_gate() || !gi::started() || !r || owner == 0) return submit(owner, r, done, user, out, nullptr);
    auto* s = new FuelShim{owner, done, user, {}, 0};
    const KilnResult rc = submit(owner, r, &fuel_done, s, out, &s->caller_pending);
    if (rc != KILN_OK) delete s;
    return rc;
}

// ---- scales ----
KilnResult gear_scale(KilnOwner owner, const KilnItemsGearScale* s) {
    if (from_gate() || !gi::started() || !s || s->size < sizeof *s) return kitems::scale_set(s);
    KilnItemsGearScale before{};
    before.size = sizeof before;
    const bool had = kitems::scale_read(s->entity, s->stamp, &before) == KILN_OK;
    if (!had) before.power = before.armor = 1;
    const KilnResult rc = kitems::scale_set(s);
    if (rc == KILN_OK) {
        KilnItemsGearScale after{};
        after.size = sizeof after;
        if (kitems::scale_read(s->entity, s->stamp, &after) != KILN_OK) after.power = after.armor = 1;
        after.entity = s->entity, after.stamp = s->stamp;
        gi::scale_done(owner, before, after);
    }
    return rc;
}

}  // namespace kiln::gate_items_front
