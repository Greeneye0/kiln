// SPDX-License-Identifier: MIT
// gate: binder itemState inventoryState (the Gate's item- and holder-keyed kinds over kiln.items)
//
// The itemState and inventoryState binders (gate_items.h). Portable C++20 with no Windows dependency: the game access is
// the Backend's (gate_items_live.cpp in kiln-items.dll, fakes in tests/gate_items_test.cpp).
#include "gate_items.h"

#include <algorithm>
#include <cstdio>
#include <cstring>
#include <map>
#include <memory>
#include <mutex>

#include "../../core/src/gate_schema.g.h"

namespace kiln::gate_items {

namespace schema = kiln::gate::schema;
namespace act = kiln::gate::actions;
using json = nlohmann::json;

namespace {
bool dec(std::string_view s, uint64_t max, uint64_t* out) {
    if (s.empty() || s.size() > 20) return false;
    uint64_t v = 0;
    for (char c : s) {
        if (c < '0' || c > '9') return false;
        const uint64_t d = static_cast<uint64_t>(c - '0');
        if (v > (UINT64_MAX - d) / 10) return false;
        v = v * 10 + d;
        if (v > max) return false;
    }
    *out = v;
    return true;
}
}  // namespace

uint32_t stamp_of(uint64_t b) {
    // Kiln.Gate's GateKey.Of(ItemInstanceRef) carries the entity's serial: Kiln.Items' stamp in the Items place
    // (IdentitySources.Stamp: bits 60-63 = place + 1 = 2, bits 0-59 = the stamp)
    if ((b >> 60) == 2) b &= 0x0fffffffffffffffull;
    return b <= 0xffffffffull ? static_cast<uint32_t>(b) : 0;
}
bool parse_item(std::string_view t, KilnEntity* entity, uint32_t* stamp) {
    if (t.rfind("ie:", 0) != 0) return false;
    t.remove_prefix(3);
    const size_t dot = t.find('.');
    uint64_t e = 0, s = 0;
    if (dot == std::string_view::npos || !dec(t.substr(0, dot), 0xffffffffull, &e) || !dec(t.substr(dot + 1), UINT64_MAX, &s) || !e)
        return false;
    const uint32_t st = stamp_of(s);
    if (!st) return false;
    *entity = static_cast<KilnEntity>(e), *stamp = st;
    return true;
}
bool parse_holder(std::string_view t, KilnEntity* entity) {
    // h:<entity>, or e:<entity>[.<serial>] (Kiln.Gate's GateKey.Of(EntityId) / Of(EntityRef): the holder is the entity)
    const bool h = t.rfind("h:", 0) == 0, e = t.rfind("e:", 0) == 0;
    if (!h && !e) return false;
    t.remove_prefix(2);
    if (e) t = t.substr(0, t.find('.'));
    uint64_t v = 0;
    if (!dec(t, 0xffffffffull, &v) || !v) return false;
    *entity = static_cast<KilnEntity>(v);
    return true;
}

namespace {

KilnContentValue vint(int64_t i) {
    KilnContentValue v{};
    v.type = KILN_CV_INT, v.i = i, v.f = static_cast<double>(i);
    return v;
}
KilnContentValue vflt(double f) {
    KilnContentValue v{};
    v.type = KILN_CV_FLOAT, v.f = f;
    return v;
}
KilnContentValue vbool(bool b) {
    KilnContentValue v{};
    v.type = KILN_CV_BOOL, v.i = b, v.f = b;
    return v;
}
void refuse(KilnGateResult* out, std::string_view why) {
    out->outcome = KILN_GATE_REFUSED;
    const size_t n = std::min(why.size(), sizeof out->reason - 1);
    std::memcpy(out->reason, why.data(), n);
    out->reason[n] = 0;
}

enum Field : uint32_t { Durability, DurabilityMax, Level, Rarity, Enhancements, PowerScale, ArmourScale, Fuel, FuelMax, Gem, GemLevel, Dye,
                        Equipped, FieldCount };
constexpr const char* kItemNames[FieldCount] = {"durability", "durabilityMax", "level",   "rarity", "enhancements", "powerScale", "armourScale",
                                                "fuel",       "fuelMax",       "gem",     "gemLevel", "dye",        "equipped"};

struct State {
    const KilnGateInternalApi* gate = nullptr;
    KilnOwner service = 0;
    Backend be;
    KilnGateKindDesc item{}, inv{};
    uint32_t item_kind = 0, item_first = 0, inv_kind = 0, inv_first = 0;
    uint32_t idx[FieldCount] = {};           // kind-local index of each itemState field
    uint32_t slots = 0;                       // inventoryState.slots
    std::unique_ptr<act::Table> table;        // inventoryState's actions
    std::mutex mu;  // a leaf: the held writes' dedupe
    std::map<std::tuple<KilnEntity, uint32_t, uint32_t>, std::pair<int64_t, uint64_t>> sent;  // (entity, stamp, field) -> (value, step)
};
std::unique_ptr<State> S;

uint64_t step_now() { return S->be.step ? S->be.step(S->be.user) : 0; }
int field_of_index(uint32_t local) {
    for (uint32_t f = 0; f < FieldCount; ++f)
        if (S->idx[f] == local) return static_cast<int>(f);
    return -1;
}
// one form of an item key for every path (a ref's text, Kiln.Gate's GateKey.Of(ItemInstanceRef) binary key, the old
// APIs' notes): b is the item entity's serial as Kiln.Api's identity sources make it, Kiln.Items' stamp in the Items place
// (bits 60-63 = 2), so every path names the same Gate cell
KilnGateKey item_key(KilnEntity e, uint32_t stamp) {
    return KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ITEM, e, (2ull << 60) | stamp};
}
KilnGateKey holder_key(KilnEntity e) { return KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_HOLDER, e, 0}; }
const char* gone() { return "gate:stale_key: the item entity is gone or is another item now (its stamp moved on)"; }

// ---- one pending write or action ----
struct Pend {
    uint64_t ticket = 0;
    int32_t field = -1;   // an itemState Field
    int32_t action = -1;  // an inventoryState action index
    KilnOwner owner = 0;
    KilnGateKey key{};
    int64_t asked = 0;    // a value write's value (the game may keep another: CLAMPED)
};
void on_done(void* ctx, const Done& d) {
    std::unique_ptr<Pend> p(static_cast<Pend*>(ctx));
    if (!S || !p) return;
    if (p->field >= 0) {  // the write arrived: a hold may send the value again when the game changes it
        std::lock_guard l(S->mu);
        S->sent.erase({static_cast<KilnEntity>(p->key.a), stamp_of(p->key.b), static_cast<uint32_t>(p->field)});
    }
    if (!p->ticket) return;
    const uint32_t outcome = d.ok ? KILN_GATE_APPLIED : d.dropped ? KILN_GATE_DROPPED : KILN_GATE_REFUSED;
    const std::string why = d.ok ? std::string() : (d.dropped ? "gate:stale_key: " : "gate:refused: ") + (d.message.empty() ? std::string("kiln.items did not do it") : d.message);
    if (p->action >= 0) {
        S->table->complete(S->gate, p->ticket, static_cast<uint32_t>(p->action), p->owner, p->key, step_now(), outcome, d.receipt, why);
        return;
    }
    KilnGateResult r{};
    r.size = sizeof r, r.ticket = p->ticket, r.step = step_now(), r.outcome = outcome, r.after = d.after;
    r.field = S->item_first + S->idx[p->field];
    std::snprintf(r.reason, sizeof r.reason, "%s", why.c_str());
    // the game kept another value than the one asked (durability within its maximum, fuel within the tank): CLAMPED with it
    // (review of G8)
    if (outcome == KILN_GATE_APPLIED && d.after.type != KILN_CV_NONE && d.after.i != p->asked) {
        r.outcome = KILN_GATE_CLAMPED;
        std::snprintf(r.reason, sizeof r.reason, "gate:range: the game kept %lld (asked %lld)", static_cast<long long>(d.after.i),
                      static_cast<long long>(p->asked));
    }
    S->gate->complete(p->ticket, &r);
}

// ---- itemState ----
KilnResult KILN_CALL i_resolve(void*, KilnStr text, KilnGateKey* out) {
    KilnEntity e = 0;
    uint32_t s = 0;
    if (!parse_item(act::sv(text), &e, &s)) return KILN_ERR_NOT_FOUND;
    *out = item_key(e, s);
    return KILN_OK;
}
KilnResult KILN_CALL i_format(void*, const KilnGateKey* k, char* buf, size_t cap, size_t* len) {
    *len = static_cast<size_t>(std::snprintf(buf, cap, "ie:%u.%u", static_cast<uint32_t>(k->a), stamp_of(k->b)));
    return KILN_OK;
}
bool instance(const KilnGateKey* k, KilnItemsInstance* out) {
    *out = KilnItemsInstance{};
    out->entity = static_cast<KilnEntity>(k->a);
    const uint32_t stamp = stamp_of(k->b);
    return k->kind == KILN_GATE_KEY_ITEM && stamp && S->be.instance && S->be.instance(S->be.user, static_cast<KilnEntity>(k->a), stamp, out);
}
int32_t KILN_CALL i_alive(void*, const KilnGateKey* k) {
    KilnItemsInstance in;
    return instance(k, &in) ? 1 : 0;
}
KilnResult KILN_CALL i_read(void*, const KilnGateKey* k, uint32_t local, KilnContentValue* out) {
    const int f = field_of_index(local);
    if (f < 0) return KILN_ERR_INVALID_ARGUMENT;
    const KilnEntity e = static_cast<KilnEntity>(k->a);
    const uint32_t stamp = stamp_of(k->b);
    if (f == PowerScale || f == ArmourScale) {
        KilnItemsInstance in;
        if (!instance(k, &in)) return KILN_ERR_NOT_FOUND;
        KilnItemsGearScale s{};
        s.size = sizeof s, s.power = 1, s.armor = 1;
        if (S->be.scale) S->be.scale(S->be.user, e, stamp, &s);
        return *out = vflt(f == PowerScale ? s.power : s.armor), KILN_OK;
    }
    if (f == Rarity) {
        KilnItemsGearState g{};
        if (!S->be.gear || !S->be.gear(S->be.user, e, stamp, &g)) return KILN_ERR_NOT_FOUND;
        if (!(g.flags & KILN_ITEMS_GEAR_HAS_PERKS)) return KILN_ERR_UNAVAILABLE;
        return *out = vint(g.rarity), KILN_OK;
    }
    KilnItemsInstance in;
    if (!instance(k, &in)) return KILN_ERR_NOT_FOUND;
    const uint32_t fl = in.flags;
    switch (f) {
        case Durability: return fl & KILN_ITEMS_INSTANCE_DURABILITY ? (*out = vint(in.durability), KILN_OK) : KILN_ERR_UNAVAILABLE;
        case DurabilityMax: return fl & KILN_ITEMS_INSTANCE_DURABILITY ? (*out = vint(in.durability_max), KILN_OK) : KILN_ERR_UNAVAILABLE;
        case Level: return fl & KILN_ITEMS_INSTANCE_LEVEL ? (*out = vint(in.level), KILN_OK) : KILN_ERR_UNAVAILABLE;
        case Enhancements: return fl & KILN_ITEMS_INSTANCE_PERKS ? (*out = vint(in.perks_unlocked), KILN_OK) : KILN_ERR_UNAVAILABLE;
        case Fuel: return fl & KILN_ITEMS_INSTANCE_FUEL ? (*out = vint(in.fuel), KILN_OK) : KILN_ERR_UNAVAILABLE;
        case FuelMax: return fl & KILN_ITEMS_INSTANCE_FUEL ? (*out = vint(in.fuel_max), KILN_OK) : KILN_ERR_UNAVAILABLE;
        case Gem: return fl & KILN_ITEMS_INSTANCE_GEM ? (*out = vint(in.gem), KILN_OK) : KILN_ERR_UNAVAILABLE;
        case GemLevel: return fl & KILN_ITEMS_INSTANCE_GEM ? (*out = vint(in.gem_level), KILN_OK) : KILN_ERR_UNAVAILABLE;
        case Dye: return fl & KILN_ITEMS_INSTANCE_DYE ? (*out = vint(in.dye), KILN_OK) : (*out = vint(0), KILN_OK);
        case Equipped: return *out = vbool((fl & KILN_ITEMS_INSTANCE_EQUIPPED) != 0), KILN_OK;
        default: return KILN_ERR_INVALID_ARGUMENT;
    }
}
KilnResult KILN_CALL i_write(void*, const KilnGateKey* k, const KilnGateBindWrite* w, KilnGateResult* out) {
    if (!S || !k || !w || !out) return KILN_ERR_INVALID_ARGUMENT;
    out->outcome = KILN_GATE_APPLIED;
    const int f = field_of_index(w->field);
    if (f < 0) return refuse(out, "gate:read_only: this itemState field cannot be written"), KILN_OK;
    const KilnEntity e = static_cast<KilnEntity>(k->a);
    const uint32_t stamp = stamp_of(k->b);
    if (f == PowerScale || f == ArmourScale) {
        KilnItemsGearScale s{};
        s.size = sizeof s, s.power = 1, s.armor = 1;
        if (S->be.scale) S->be.scale(S->be.user, e, stamp, &s);
        s.size = sizeof s, s.entity = e, s.stamp = stamp;
        s.flags = KILN_ITEMS_SCALE_POWER | KILN_ITEMS_SCALE_ARMOR;
        (f == PowerScale ? s.power : s.armor) = static_cast<float>(w->value.type == KILN_CV_FLOAT ? w->value.f : static_cast<double>(w->value.i));
        const KilnResult rc = S->be.scale_set ? S->be.scale_set(S->be.user, s) : KILN_ERR_UNAVAILABLE;
        if (rc == KILN_ERR_NOT_FOUND) return refuse(out, gone()), KILN_OK;
        if (rc != KILN_OK) return refuse(out, "gate:unmapped: kiln.items' scales are off on this build (items.gear.power / .armor)"), KILN_OK;
        out->after = vflt(f == PowerScale ? s.power : s.armor);
        return KILN_OK;
    }
    const int64_t asked = w->value.type == KILN_CV_FLOAT ? static_cast<int64_t>(w->value.f) : w->value.i;
    // INT3b: a durability or fuel above the item's own maximum is kept at the maximum by the game. Write the maximum, and answer
    // a hold's write (it has no ticket, so the gear write's later CLAMPED never reaches the Gate) CLAMPED with it at once: the
    // Gate then keeps that value and neither counts a game change nor sends the hold's value again at every check (the lab: a
    // pin of 434 above 284 counted ~60 game changes a second). A ONCE write stays PENDING and completes CLAMPED (on_done).
    int64_t v = asked;
    if (f == Durability || f == Fuel) {
        KilnItemsInstance in;
        if (instance(k, &in)) {
            const bool has = f == Durability ? (in.flags & KILN_ITEMS_INSTANCE_DURABILITY) != 0 : (in.flags & KILN_ITEMS_INSTANCE_FUEL) != 0;
            const int64_t max = f == Durability ? in.durability_max : in.fuel_max;
            if (has && max >= 0 && v > max) v = max;
        }
    }
    const bool held_clamped = v != asked && !(w->bind == KILN_GATE_BIND_ONCE && w->ticket);
    if (w->ticket == 0) {  // a hold re-applied while the same write is still on its way: once is enough
        std::lock_guard l(S->mu);
        auto& s = S->sent[{e, stamp, static_cast<uint32_t>(f)}];
        const uint64_t now = step_now();
        if (s.first == v && s.second != 0 && s.second + 3 >= now) return KILN_OK;
        s = {v, now ? now : 1};
    }
    auto* p = new Pend{w->bind == KILN_GATE_BIND_ONCE ? w->ticket : 0, f, -1, w->owner, *k, asked};
    KilnResult rc;
    if (f == Fuel) {
        rc = S->be.fuel_set ? S->be.fuel_set(S->be.user, e, static_cast<int32_t>(v), &on_done, p) : KILN_ERR_UNAVAILABLE;
    } else {
        GearChange c;
        c.entity = e, c.stamp = stamp;
        switch (f) {
            case Durability: c.flags = kDurabilitySet, c.durability = static_cast<int32_t>(v); break;
            case DurabilityMax: c.flags = KILN_ITEMS_GEAR_DURABILITY_MAX, c.durability_max = static_cast<int32_t>(v); break;
            case Level: c.flags = KILN_ITEMS_GEAR_LEVEL, c.level = static_cast<uint32_t>(v); break;
            // a rarity is the item's enhancement slots (rarity + 1); max durability follows it as the game's upgrade does
            case Rarity: c.flags = KILN_ITEMS_GEAR_AVAILABLE | KILN_ITEMS_GEAR_DURABILITY_REFRESH, c.available = static_cast<uint8_t>(v + 1); break;
            case Enhancements: c.flags = KILN_ITEMS_GEAR_UNLOCKED, c.unlocked = static_cast<uint8_t>(v); break;
            default: delete p; return refuse(out, "gate:read_only: this itemState field cannot be written"), KILN_OK;
        }
        rc = S->be.gear_write ? S->be.gear_write(S->be.user, c, &on_done, p) : KILN_ERR_UNAVAILABLE;
    }
    if (rc != KILN_OK) {
        delete p;
        return refuse(out, rc == KILN_ERR_NOT_FOUND ? gone()
                         : rc == KILN_ERR_BUFFER_TOO_SMALL ? "gate:queue_full: kiln.items has too many writes waiting"
                         : rc == KILN_ERR_INVALID_ARGUMENT ? "gate:range: kiln.items refused the value"
                                                           : "gate:unmapped: kiln.items cannot write this on this build"),
               KILN_OK;
    }
    if (w->bind == KILN_GATE_BIND_ONCE && w->ticket) out->outcome = KILN_GATE_PENDING;
    if (held_clamped) {
        out->outcome = KILN_GATE_CLAMPED, out->after = vint(static_cast<int32_t>(v));
        std::snprintf(out->reason, sizeof out->reason, "gate:range: the game keeps the item's %s within its maximum (%lld; asked %lld)",
                      f == Durability ? "durability" : "fuel", static_cast<long long>(v), static_cast<long long>(asked));
    }
    return KILN_OK;
}

// ---- inventoryState ----
KilnResult KILN_CALL h_resolve(void*, KilnStr text, KilnGateKey* out) {
    KilnEntity e = 0;
    if (!parse_holder(act::sv(text), &e)) return KILN_ERR_NOT_FOUND;
    *out = holder_key(e);
    return KILN_OK;
}
KilnResult KILN_CALL h_format(void*, const KilnGateKey* k, char* buf, size_t cap, size_t* len) {
    *len = static_cast<size_t>(std::snprintf(buf, cap, "h:%u", static_cast<uint32_t>(k->a)));
    return KILN_OK;
}
int32_t KILN_CALL h_alive(void*, const KilnGateKey* k) {
    std::vector<SlotRow> rows;
    return (k->kind == KILN_GATE_KEY_HOLDER || k->kind == KILN_GATE_KEY_ENTITY) && S->be.slots && S->be.slots(S->be.user, static_cast<KilnEntity>(k->a), &rows) == KILN_OK ? 1 : 0;
}
KilnResult KILN_CALL h_read(void*, const KilnGateKey*, uint32_t, KilnContentValue*) { return KILN_ERR_INVALID_ARGUMENT; }
KilnResult KILN_CALL h_read_json(void*, const KilnGateKey* k, uint32_t local, char* buf, size_t cap, size_t* len) {
    if (local != S->slots) return KILN_ERR_INVALID_ARGUMENT;
    std::vector<SlotRow> rows;
    if (!S->be.slots) return KILN_ERR_UNAVAILABLE;
    if (const KilnResult rc = S->be.slots(S->be.user, static_cast<KilnEntity>(k->a), &rows)) return rc;
    json a = json::array();
    for (const SlotRow& r : rows) {
        json o = {{"slot", r.slot}, {"item", S->be.id_of ? S->be.id_of(S->be.user, r.item) : std::to_string(r.item)}, {"itemId", r.item},
                  {"count", r.count}};
        if (r.flat) o["flatSlot"] = r.flat;
        if (r.pide && r.stamp) o["itemState"] = "ie:" + std::to_string(r.pide) + "." + std::to_string(r.stamp);
        if (r.equipped) o["equipped"] = true;
        a.push_back(std::move(o));
    }
    const std::string t = a.dump();
    *len = t.size();
    if (buf && cap) std::snprintf(buf, cap, "%s", t.c_str());
    return KILN_OK;
}
KilnResult KILN_CALL h_write(void*, const KilnGateKey*, const KilnGateBindWrite* w, KilnGateResult* out) {
    if (w && w->bind == KILN_GATE_BIND_REVERT) return KILN_OK;  // a read view: nothing of a mod's to put back
    return refuse(out, "gate:read_only: inventoryState's slots are a read view (use the actions)"), KILN_OK;
}
KilnResult KILN_CALL h_action(void*, const KilnGateKey* key, const KilnGateBindWrite* w, KilnGateResult* out) {
    return S && S->table ? S->table->dispatch(key, w, out) : KILN_ERR_UNAVAILABLE;
}

bool item_arg(act::Call& c, const char* name, KilnItemId* out) {
    const std::string id = c.args.text(name);
    if (id.empty()) return *out = 0, true;
    if (!S->be.item_of || !S->be.item_of(S->be.user, id, out) || !*out) {
        const std::string action(act::sv(c.action.name));
        if (S->be.items_read && !S->be.items_read(S->be.user))  // the id was not looked up at all
            c.refuse("gate:unavailable: " + action + ": the game's items are not read yet (a few seconds after a world starts), so " +
                     id + " cannot be looked up: nothing happened");
        else c.refuse("gate:range: " + action + ": no item " + id + " in this game");
        return false;
    }
    return true;
}
void start_action(act::Call& c, KilnResult rc, Pend* p) {
    if (rc == KILN_OK) return c.pending();
    delete p;
    c.refuse(rc == KILN_ERR_UNAVAILABLE ? "gate:unmapped: kiln.items cannot do this on this build now"
           : rc == KILN_ERR_INVALID_ARGUMENT ? "gate:range: kiln.items refused the arguments"
                                             : "gate:refused: kiln.items did not take the request");
}
Pend* pend(const act::Call& c) { return new Pend{c.w.ticket, -1, static_cast<int32_t>(c.index), c.w.owner, c.key, 0}; }

void a_give(void*, act::Call& c) {
    KilnItemsRequestEx r{};
    r.base.size = sizeof r;
    r.base.entity = static_cast<KilnEntity>(c.key.a);
    if (!item_arg(c, "item", &r.base.item)) return;
    r.base.count = static_cast<uint32_t>(c.args.integer("count", 1));
    if (c.args.has("level")) r.base.flags |= KILN_ITEMS_LEVEL, r.base.level = static_cast<uint32_t>(c.args.integer("level"));
    if (c.args.has("rarity")) r.base.flags |= KILN_ITEMS_RARITY, r.base.rarity = static_cast<uint8_t>(c.args.integer("rarity"));
    if (c.args.flag("allOrNothing")) r.base.flags |= KILN_ITEMS_ALL_OR_NOTHING;
    if (c.args.flag("notify")) r.base.flags |= KILN_ITEMS_NOTIFY;
    r.base.slot = static_cast<KilnSlotId>(c.args.integer("slot"));
    Pend* p = pend(c);
    start_action(c, S->be.give ? S->be.give(S->be.user, r, &on_done, p) : KILN_ERR_UNAVAILABLE, p);
}
void a_take(void*, act::Call& c) {
    KilnItemsRequest r{};
    r.size = sizeof r;
    r.entity = static_cast<KilnEntity>(c.key.a);
    if (!item_arg(c, "item", &r.item)) return;
    r.count = static_cast<uint32_t>(c.args.integer("count", 1));
    r.slot = static_cast<KilnSlotId>(c.args.integer("slot"));
    Pend* p = pend(c);
    start_action(c, S->be.take ? S->be.take(S->be.user, r, &on_done, p) : KILN_ERR_UNAVAILABLE, p);
}
void a_move(void*, act::Call& c) {
    KilnItemsMoveRequest r{};
    r.size = sizeof r;
    r.kind = KILN_MOVE_STACK;
    r.from = static_cast<KilnEntity>(c.key.a);
    r.to = static_cast<KilnEntity>(c.args.integer("to"));
    if (r.to == r.from) return c.refuse("gate:range: move: \"to\" is another holder (a move within one holder is the game's drag)");
    r.slot = static_cast<KilnSlotId>(c.args.integer("from"));
    r.to_slot = static_cast<KilnSlotId>(c.args.integer("toSlot"));
    r.count = static_cast<uint32_t>(c.args.integer("count"));
    if (c.args.flag("actionBar")) r.flags |= KILN_ITEMS_MOVE_ACTIONBAR;
    if (c.args.flag("equipped")) r.flags |= KILN_ITEMS_MOVE_EQUIPPED;
    KilnItemId expect = 0;
    if (!item_arg(c, "item", &expect)) return;
    Pend* p = pend(c);
    start_action(c, S->be.move ? S->be.move(S->be.user, r, expect, &on_done, p) : KILN_ERR_UNAVAILABLE, p);
}
void equip_req(act::Call& c, bool off) {
    KilnItemsEquipRequest r{};
    r.size = sizeof r;
    r.player = static_cast<KilnEntity>(c.key.a);
    r.flags = off ? KILN_ITEMS_EQUIP_UNEQUIP : 0;
    r.equipment_slot = static_cast<uint8_t>(c.args.integer("equipmentSlot", off ? 0 : KILN_ITEMS_EQUIP_ANY));
    if (!off) r.slot = static_cast<KilnSlotId>(c.args.integer("slot"));
    Pend* p = pend(c);
    start_action(c, S->be.equip ? S->be.equip(S->be.user, r, &on_done, p) : KILN_ERR_UNAVAILABLE, p);
}
void a_equip(void*, act::Call& c) { equip_req(c, false); }
void a_unequip(void*, act::Call& c) { equip_req(c, true); }
void a_rename(void*, act::Call& c) {
    KilnItemsRenameRequest r{};
    r.size = sizeof r;
    r.entity = static_cast<KilnEntity>(c.key.a);
    const std::string t = c.args.text("text");
    if (t.size() > KILN_ITEMS_NAME_CAPACITY) return c.refuse("gate:range: rename: the text is too long");
    std::memcpy(r.text, t.data(), t.size());
    r.len = static_cast<uint32_t>(t.size());
    Pend* p = pend(c);
    start_action(c, S->be.rename ? S->be.rename(S->be.user, r, &on_done, p) : KILN_ERR_UNAVAILABLE, p);
}

uint32_t index_in(const KilnGateFieldDesc* fields, uint32_t n, std::string_view name) {
    for (uint32_t i = 0; i < n; ++i)
        if (act::sv(fields[i].name) == name) return i;
    return UINT32_MAX;
}

}  // namespace

bool start(const KilnGateInternalApi* gate, const KilnGateActionsInternalApi* actions, KilnOwner service, const Backend& b,
           std::string* why) {
    if (S) return true;
    if (!gate || gate->header.version != KILN_GATE_INTERNAL_VERSION || gate->kind_desc_size != sizeof(KilnGateKindDesc) ||
        gate->bind_write_size != sizeof(KilnGateBindWrite)) {
        if (why) *why = "kiln.internal.gate is not this build's";
        return false;
    }
    auto s = std::make_unique<State>();
    s->gate = gate, s->service = service, s->be = b;
    S = std::move(s);
    for (uint32_t f = 0; f < FieldCount; ++f) S->idx[f] = index_in(schema::kItemStateFields, schema::kItemStateFieldCount, kItemNames[f]);
    S->slots = index_in(schema::kInventoryStateFields, schema::kInventoryStateFieldCount, "slots");
    KilnGateKindDesc& d = S->item;
    d.size = sizeof d, d.space = KILN_GATE_SPACE_INST;
    d.registry = KilnStr{schema::kItemStateRegistry, sizeof(schema::kItemStateRegistry) - 1};
    d.fields = schema::kItemStateFields, d.field_count = schema::kItemStateFieldCount;
    d.key_kind = schema::kItemStateKey, d.world_kind = KILN_WORLD_SERVER, d.side = schema::kItemStateSide, d.hold_point = KILN_GATE_POINT_PRE;
    d.resolve_key = &i_resolve, d.format_key = &i_format, d.key_alive = &i_alive, d.read = &i_read, d.write = &i_write;
    KilnGateKindDesc& h = S->inv;
    h.size = sizeof h, h.space = KILN_GATE_SPACE_INST;
    h.registry = KilnStr{schema::kInventoryStateRegistry, sizeof(schema::kInventoryStateRegistry) - 1};
    h.fields = schema::kInventoryStateFields, h.field_count = schema::kInventoryStateFieldCount;
    h.key_kind = schema::kInventoryStateKey, h.world_kind = KILN_WORLD_SERVER, h.side = schema::kInventoryStateSide, h.hold_point = KILN_GATE_POINT_PRE;
    h.resolve_key = &h_resolve, h.format_key = &h_format, h.key_alive = &h_alive, h.read = &h_read, h.read_json = &h_read_json;
    h.write = &h_write, h.action = &h_action;
    if (gate->register_kind(service, &d, &S->item_kind, &S->item_first) != KILN_OK ||
        gate->register_kind(service, &h, &S->inv_kind, &S->inv_first) != KILN_OK) {
        if (why) *why = "the Gate refused the itemState or inventoryState kind";
        if (S->item_kind) gate->unregister_kind(service, S->item_kind);
        S.reset();
        return false;
    }
    S->table = std::make_unique<act::Table>(schema::kInventoryStateActions, schema::kInventoryStateActionCount);
    S->table->on(schema::kInventoryStateActGive, &a_give, nullptr);
    S->table->on(schema::kInventoryStateActTake, &a_take, nullptr);
    S->table->on(schema::kInventoryStateActMove, &a_move, nullptr);
    S->table->on(schema::kInventoryStateActEquip, &a_equip, nullptr);
    S->table->on(schema::kInventoryStateActUnequip, &a_unequip, nullptr);
    S->table->on(schema::kInventoryStateActRename, &a_rename, nullptr);
    S->table->attach(actions, service, h, S->inv_first);
    return true;
}

void stop() {
    if (S && S->gate) {
        if (S->item_kind) S->gate->unregister_kind(S->service, S->item_kind);
        if (S->inv_kind) S->gate->unregister_kind(S->service, S->inv_kind);
    }
    S.reset();
}
bool started() { return S != nullptr; }
void session_end() {
    if (!S) return;
    std::lock_guard l(S->mu);
    S->sent.clear();
}
uint32_t field(std::string_view registry, std::string_view name) {
    if (!S) return 0;
    if (registry == "itemState") {
        const uint32_t i = index_in(schema::kItemStateFields, schema::kItemStateFieldCount, name);
        return i == UINT32_MAX ? 0 : S->item_first + i;
    }
    const uint32_t i = index_in(schema::kInventoryStateFields, schema::kInventoryStateFieldCount, name);
    return i == UINT32_MAX ? 0 : S->inv_first + i;
}

// ===================================================================================================== front-ends ==

void gear_done(KilnOwner owner, const KilnItemsGearResult& r, std::string_view source) {
    if (!S || !owner  || r.status != KILN_ITEMS_GEAR_DONE || !r.changed || (r.flags & KILN_ITEMS_GEAR_DRY_RUN)) return;
    const KilnGateKey key = item_key(r.entity, r.stamp);
    const KilnStr src{source.data(), source.size()};
    auto note = [&](Field f, int64_t before, int64_t after) {
        if (before == after || S->idx[f] == UINT32_MAX) return;
        const KilnContentValue b = vint(before), a = vint(after);
        S->gate->note(owner, S->item_first + S->idx[f], &key, &b, &a, KILN_GATE_ONCE, src);
    };
    note(Durability, r.before.durability, r.after.durability);
    note(DurabilityMax, r.before.durability_max, r.after.durability_max);
    note(Level, r.before.level, r.after.level);
    note(Rarity, r.before.rarity, r.after.rarity);
    note(Enhancements, r.before.unlocked, r.after.unlocked);
}

void scale_done(KilnOwner owner, const KilnItemsGearScale& before, const KilnItemsGearScale& after) {
    if (!S || !owner ) return;
    const KilnGateKey key = item_key(after.entity, after.stamp);
    auto note = [&](Field f, float b, float a) {
        if (b == a || S->idx[f] == UINT32_MAX) return;
        const KilnContentValue vb = vflt(b), va = vflt(a);
        S->gate->note(owner, S->item_first + S->idx[f], &key, &vb, &va, KILN_GATE_ONCE, KilnStr{"Items.GearScale", 15});
    };
    note(PowerScale, before.power, after.power);
    note(ArmourScale, before.armor, after.armor);
}

void fuel_done(KilnOwner owner, KilnEntity container, uint32_t stamp, int32_t before, int32_t after) {
    if (!S || !owner  || before == after || !stamp || S->idx[Fuel] == UINT32_MAX) return;
    const KilnGateKey key = item_key(container, stamp);
    const KilnContentValue b = vint(before), a = vint(after);
    S->gate->note(owner, S->item_first + S->idx[Fuel], &key, &b, &a, KILN_GATE_ONCE, KilnStr{"Items.Fuel", 10});
}

void action_done(KilnOwner owner, Act a, KilnEntity holder, std::string_view args, std::string_view receipt, bool ok,
                 std::string_view why, std::string_view source) {
    if (!S || !owner  || !S->table) return;
    static const uint32_t index[] = {schema::kInventoryStateActGive, schema::kInventoryStateActTake, schema::kInventoryStateActMove,
                                     schema::kInventoryStateActEquip, schema::kInventoryStateActUnequip, schema::kInventoryStateActRename};
    S->table->noted(owner, index[static_cast<uint32_t>(a)], holder_key(holder), step_now(), args, ok ? receipt : std::string_view(), source,
                    ok ? KILN_GATE_APPLIED : KILN_GATE_REFUSED, why);
}

}  // namespace kiln::gate_items
