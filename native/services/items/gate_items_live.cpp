// SPDX-License-Identifier: MIT
// gate: binder itemState inventoryState (the production Backend: kiln.items' own table, its scales and stamps)
//
// The itemState / inventoryState binders' game access in kiln-items.dll (gate_items.h): kiln.items' table under kiln-items'
// own owner, inside gate_items_front::FromGate (the front-ends' shims leave the binder's calls alone: the Gate owns them).
#include "gate_items_live.h"

#include <algorithm>
#include <atomic>
#include <cctype>
#include <cstdio>
#include <cstring>
#include <memory>
#include <string>

#include "gate_items.h"
#include "gate_items_front.h"
#include "instances.h"
#include "scale.h"

namespace kiln::gate_items_live {
namespace {

namespace gi = kiln::gate_items;
using Front = kiln::gate_items_front::FromGate;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnItemsApi* g_t = nullptr;
bool g_started = false;

struct Ctx {
    gi::DoneFn fn;
    void* ctx;
    uint32_t flags;  // gear: the request's flags (which value the result names)
};

const char* status_name(int32_t s) {
    static const char* const n[] = {"done", "partial", "noRoom", "notEnough", "noInventory", "unknownItem", "slotChanged", "refused",
                                    "unavailable", "dropped"};
    return s >= 0 && s <= 9 ? n[s] : "?";
}

// ---- itemState ----
bool instance(void*, KilnEntity e, uint32_t stamp, KilnItemsInstance* out) {
    *out = KilnItemsInstance{};
    out->entity = e;
    return g_t->read_instances(out, 1, sizeof *out, 0) == KILN_OK && (out->flags & KILN_ITEMS_INSTANCE_FOUND) && out->stamp == stamp;
}
bool gear(void*, KilnEntity e, uint32_t stamp, KilnItemsGearState* out) { return g_t->gear_read(e, stamp, out) == KILN_OK; }
bool scale(void*, KilnEntity e, uint32_t stamp, KilnItemsGearScale* out) {
    out->size = sizeof *out;
    return g_t->gear_scale_read(e, stamp, out) == KILN_OK;
}
void KILN_CALL gear_cb(const KilnItemsGearResult* r, void* user) {
    std::unique_ptr<Ctx> c(static_cast<Ctx*>(user));
    gi::Done d;
    d.status = r->status;
    d.ok = r->status == KILN_ITEMS_GEAR_DONE;
    d.dropped = r->status == KILN_ITEMS_GEAR_STALE || r->status == KILN_ITEMS_GEAR_DROPPED;
    d.message = r->message;
    const KilnItemsGearState& a = r->after;
    const uint32_t f = c->flags;
    d.after.type = KILN_CV_INT;
    d.after.i = (f & KILN_ITEMS_GEAR_DURABILITY) ? a.durability : (f & KILN_ITEMS_GEAR_DURABILITY_MAX) ? a.durability_max
              : (f & KILN_ITEMS_GEAR_LEVEL) ? a.level : (f & KILN_ITEMS_GEAR_AVAILABLE) ? a.rarity : a.unlocked;
    d.after.f = static_cast<double>(d.after.i);
    c->fn(c->ctx, d);
}
KilnResult gear_write(void*, const gi::GearChange& g, gi::DoneFn fn, void* ctx) {
    KilnItemsGearRequest r{};
    r.size = sizeof r;
    r.flags = (g.flags & ~gi::kDurabilitySet) | ((g.flags & gi::kDurabilitySet) ? KILN_ITEMS_GEAR_DURABILITY : 0u);
    r.entity = g.entity, r.stamp = g.stamp, r.available = g.available, r.unlocked = g.unlocked, r.level = g.level;
    r.durability_max = g.durability_max, r.durability = g.durability;
    auto* c = new Ctx{fn, ctx, r.flags};
    Front f;
    uint64_t t = 0;
    const KilnResult rc = g_t->gear_write(g_owner, &r, &gear_cb, c, &t);
    if (rc != KILN_OK) delete c;
    return rc;
}
KilnResult scale_set(void*, const KilnItemsGearScale& s) { return kitems::scale_set(&s); }
void KILN_CALL fuel_cb(const KilnItemsFuelResult* r, void* user) {
    std::unique_ptr<Ctx> c(static_cast<Ctx*>(user));
    gi::Done d;
    d.status = r->status;
    d.ok = r->status == KILN_ITEMS_DONE && r->matched > 0;
    d.dropped = r->status == KILN_ITEMS_DROPPED || r->status == KILN_ITEMS_NO_INVENTORY;
    d.message = r->message[0] ? r->message : (r->matched ? "" : "the item holds no water");
    if (r->change_count) d.after.type = KILN_CV_INT, d.after.i = r->changes[0].after, d.after.f = r->changes[0].after;
    c->fn(c->ctx, d);
}
KilnResult fuel_set(void*, KilnEntity e, int32_t units, gi::DoneFn fn, void* ctx) {
    KilnItemsFuelRequest r{};
    r.size = sizeof r;
    r.flags = KILN_ITEMS_FUEL_SET;
    r.entity = e, r.units = units;
    auto* c = new Ctx{fn, ctx, 0};
    Front f;
    uint64_t t = 0;
    const KilnResult rc = g_t->fuel(g_owner, &r, &fuel_cb, c, &t);
    if (rc != KILN_OK) delete c;
    return rc;
}

// ---- inventoryState ----
KilnResult slots(void*, KilnEntity holder, std::vector<gi::SlotRow>* out) {
    KilnItemsInventory info{};
    info.size = sizeof info;
    std::vector<KilnItemsSlot> s(8 * KILN_ITEMS_MAX_INVENTORIES);
    uint32_t n = 0;
    const KilnResult rc = g_t->read(holder, &info, s.data(), static_cast<uint32_t>(s.size()), &n);
    if (rc != KILN_OK && rc != KILN_ERR_BUFFER_TOO_SMALL) return rc;
    out->clear();
    for (uint32_t i = 0; i < n && i < s.size(); ++i) {
        if (!s[i].item) continue;
        gi::SlotRow row;
        row.slot = s[i].slot, row.item = s[i].item, row.count = s[i].count, row.pide = s[i].pide, row.stamp = s[i].reserved;
        row.equipped = (s[i].flags & KILN_ITEMS_SLOT_EQUIPPED) != 0;
        out->push_back(row);
    }
    return KILN_OK;
}
void KILN_CALL items_cb(const KilnItemsResult* r, void* user) {
    std::unique_ptr<Ctx> c(static_cast<Ctx*>(user));
    gi::Done d;
    d.status = r->status;
    d.ok = r->status == KILN_ITEMS_DONE || r->status == KILN_ITEMS_PARTIAL;
    d.dropped = r->status == KILN_ITEMS_DROPPED;
    d.message = r->message;
    const bool take = (c->flags & 1u) != 0;
    char rc[160];
    std::snprintf(rc, sizeof rc, "{\"status\":\"%s\",\"%s\":%u,\"requested\":%u}", status_name(r->status), take ? "taken" : "given", r->done,
                  r->requested);
    d.receipt = rc;
    c->fn(c->ctx, d);
}
KilnResult give(void*, const KilnItemsRequestEx& r, gi::DoneFn fn, void* ctx) {
    auto* c = new Ctx{fn, ctx, 0};
    Front f;
    uint64_t t = 0;
    const KilnResult rc = g_t->give(g_owner, &r.base, &items_cb, c, &t);
    if (rc != KILN_OK) delete c;
    return rc;
}
KilnResult take(void*, const KilnItemsRequest& r, gi::DoneFn fn, void* ctx) {
    auto* c = new Ctx{fn, ctx, 1};
    Front f;
    uint64_t t = 0;
    const KilnResult rc = g_t->take(g_owner, &r, &items_cb, c, &t);
    if (rc != KILN_OK) delete c;
    return rc;
}
void KILN_CALL move_cb(const KilnItemsMoveResult* r, void* user) {
    std::unique_ptr<Ctx> c(static_cast<Ctx*>(user));
    gi::Done d;
    d.status = r->status;
    d.ok = r->status == KILN_ITEMS_DONE || r->status == KILN_ITEMS_PARTIAL;
    d.dropped = r->status == KILN_ITEMS_DROPPED;
    d.message = r->message;
    char rc[96];
    std::snprintf(rc, sizeof rc, "{\"status\":\"%s\",\"moved\":%u}", status_name(r->status), r->done);
    d.receipt = rc;
    c->fn(c->ctx, d);
}
KilnResult move(void*, const KilnItemsMoveRequest& r, KilnItemId expect, gi::DoneFn fn, void* ctx) {
    // checked (31.30's MoveChecked): the slot must still hold, at kiln.items' program, what it holds now
    std::vector<gi::SlotRow> rows;
    if (const KilnResult rc = slots(nullptr, r.from, &rows)) return rc;
    const gi::SlotRow* src = nullptr;
    for (const auto& row : rows)
        if (row.slot == r.slot) src = &row;
    if (!src || (expect && src->item != expect)) return KILN_ERR_NOT_FOUND;
    KilnItemsCheckedMoveRequest q{};
    q.base = r;
    q.base.size = sizeof q;
    q.base.flags |= KILN_ITEMS_MOVE_CHECKED;
    q.source = KilnItemsSlotWitness{src->item, src->count, src->pide, src->pide ? src->stamp : 0};
    auto* c = new Ctx{fn, ctx, 0};
    Front f;
    uint64_t t = 0;
    const KilnResult rc = g_t->move(g_owner, &q.base, &move_cb, c, &t);
    if (rc != KILN_OK) delete c;
    return rc;
}
void KILN_CALL equip_cb(const KilnItemsEquipResult* r, void* user) {
    std::unique_ptr<Ctx> c(static_cast<Ctx*>(user));
    gi::Done d;
    d.status = r->status;
    d.ok = r->status == KILN_ITEMS_DONE;
    d.dropped = r->status == KILN_ITEMS_DROPPED;
    d.message = r->message;
    d.receipt = std::string("{\"status\":\"") + status_name(r->status) + "\"}";
    c->fn(c->ctx, d);
}
KilnResult equip(void*, const KilnItemsEquipRequest& r, gi::DoneFn fn, void* ctx) {
    auto* c = new Ctx{fn, ctx, 0};
    Front f;
    uint64_t t = 0;
    const KilnResult rc = g_t->equip(g_owner, &r, &equip_cb, c, &t);
    if (rc != KILN_OK) delete c;
    return rc;
}
void KILN_CALL rename_cb(const KilnItemsRenameResult* r, void* user) {
    std::unique_ptr<Ctx> c(static_cast<Ctx*>(user));
    gi::Done d;
    d.status = r->status;
    d.ok = r->status == KILN_ITEMS_RENAME_DONE;
    d.dropped = r->status == KILN_ITEMS_RENAME_DROPPED || r->status == KILN_ITEMS_RENAME_GONE;
    d.message = r->message;
    d.receipt = std::string("{\"status\":\"") + (d.ok ? "done" : "refused") + "\",\"changed\":" + (r->changed ? "true" : "false") + "}";
    c->fn(c->ctx, d);
}
KilnResult rename(void*, const KilnItemsRenameRequest& r, gi::DoneFn fn, void* ctx) {
    auto* c = new Ctx{fn, ctx, 0};
    Front f;
    uint64_t t = 0;
    KilnItemsRenameResult refusal{};
    refusal.size = sizeof refusal;
    const KilnResult rc = g_t->container_rename(g_owner, &r, &rename_cb, c, &t, &refusal);
    if (rc != KILN_OK || t == 0) {
        delete c;
        return rc != KILN_OK ? rc : KILN_ERR_INVALID_ARGUMENT;
    }
    return KILN_OK;
}

// ---- Kiln ids of items: "game:<debug name in lower case>" (the items registry's rule), "game:item_<8 hex>" ----
bool item_of(void*, std::string_view id, KilnItemId* out) {
    if (id.rfind("game:", 0) != 0) return false;
    const std::string_view name = id.substr(5);
    if (name.rfind("item_", 0) == 0 && name.size() == 13) {
        unsigned v = 0;
        if (std::sscanf(std::string(name.substr(5)).c_str(), "%8x", &v) == 1) return *out = v, true;
    }
    const std::string base(name.substr(0, name.find('~')));  // a collision's ~<guid> suffix names the same debug name
    *out = g_t->find_item(KilnStr{base.data(), base.size()});
    return *out != 0;
}
std::string id_of(void*, KilnItemId item) {
    KilnItemInfo info{};
    info.size = sizeof info;
    char buf[24];
    if (g_t->item_info(item, &info) != KILN_OK || !info.name.ptr || !info.name.len) {
        std::snprintf(buf, sizeof buf, "game:item_%08x", item);
        return buf;
    }
    std::string s("game:");
    s.append(info.name.ptr, info.name.len);
    std::transform(s.begin(), s.end(), s.begin(), [](unsigned char ch) { return static_cast<char>(std::tolower(ch)); });
    return s;
}
uint64_t step(void*) { return kitems::current_step(); }

}  // namespace

void ready(const KilnApi* api, KilnOwner owner, const KilnItemsApi* table) {
    if (g_started || !api || !table) return;
    g_api = api, g_owner = owner, g_t = table;
    const auto* gate = static_cast<const KilnGateInternalApi*>(
        api->service(KilnStr{KILN_GATE_INTERNAL_SERVICE, sizeof(KILN_GATE_INTERNAL_SERVICE) - 1}, KILN_GATE_INTERNAL_VERSION));
    const auto* acts = static_cast<const KilnGateActionsInternalApi*>(api->service(
        KilnStr{KILN_GATE_ACTIONS_INTERNAL_SERVICE, sizeof(KILN_GATE_ACTIONS_INTERNAL_SERVICE) - 1}, KILN_GATE_ACTIONS_INTERNAL_VERSION));
    gi::Backend b;
    b.instance = &instance, b.gear = &gear, b.scale = &scale, b.gear_write = &gear_write, b.scale_set = &scale_set, b.fuel_set = &fuel_set;
    b.slots = &slots, b.give = &give, b.take = &take, b.move = &move, b.equip = &equip, b.rename = &rename;
    b.item_of = &item_of, b.id_of = &id_of, b.step = &step;
    b.items_read = [](void*) { return g_t->item_count() != 0; };  // as Items.All: empty until the items are read
    std::string why;
    g_started = gi::start(gate, acts, owner, b, &why);
    const std::string line = g_started ? "items: itemState and inventoryState are kinds of the Gate (gear values, scales, fuel; give, take, move, equip, rename)"
                                       : "items: the Gate did not take itemState / inventoryState (" + why + "); kiln.items works as before";
    api->log(owner, g_started ? KILN_LOG_INFO : KILN_LOG_WARN, KilnStr{line.data(), line.size()});
}

void world_closed() {
    if (g_started) gi::session_end();
}

}  // namespace kiln::gate_items_live
