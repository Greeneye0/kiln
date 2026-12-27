// SPDX-License-Identifier: MIT
#include "../../owner_retire.h"
// Host test of the itemState and inventoryState binders (gate_items.cpp, lane G8) on the real Gate core and G10's action
// store, over a fake game (the Backend): DESIGN 10.4's "binder fakes per registry" (write, read, hold, the game's change
// journaled, release, revert, stale key), the slots view, the inventory actions with receipts and the old APIs' notes; and
// (G8p) item records saved with the world through the saved records' engine (gate_save.cpp) and its adapter on this core.
// Run by native/services/items/tests/test-gate-items.sh (ASan/UBSan).
#include "../../../core/tests/gate_test_support.h"
#include "../../../core/src/services/gate_actions_store.h"
#include "../../../core/src/services/gate_save.cpp"
#include "../../../core/src/services/gate_save_core.h"
#include "../callbacks.h"
#include "../gate_items.h"
#include "../gate_items_front.h"
#include "../instances.h"
#include "nlohmann/json.hpp"
#include "services/kiln_registry.h"

#include <deque>
#include <functional>
#include <set>

using namespace gt;
using kiln::gate::ActionStore;
using kiln::gate::Gate;
namespace gi = kiln::gate_items;

// The native submitters need the game. The stubs observe whether a short request
// reaches legacy validation with the caller's original arguments.
namespace kitems {
template<class Request, class Callback>
KilnResult validate_prefix(const Request* r, Callback done) {
    if (r && r->size < sizeof *r) {
        check(!done, "short request reached the legacy validator with its original (empty) callback");
        return KILN_ERR_INVALID_ARGUMENT;
    }
    return KILN_ERR_UNAVAILABLE;
}
KilnResult equip_submit(KilnOwner, const KilnItemsEquipRequest* r, KilnItemsEquipDoneFn done, void*, uint64_t* ticket, bool*) {
    if (ticket) *ticket = 0;
    if (r && r->size >= sizeof *r && !r->player) return KILN_ERR_INVALID_ARGUMENT;
    return validate_prefix(r, done);
}
KilnResult give_equip_submit(KilnOwner, const KilnItemsGiveEquipRequest* r, KilnItemsEquipDoneFn done, void*, uint64_t* ticket, bool*) {
    if (ticket) *ticket = 0;
    if (r && r->size >= sizeof *r && !r->player) return KILN_ERR_INVALID_ARGUMENT;
    return validate_prefix(r, done);
}
KilnResult rename_submit(KilnOwner, const KilnItemsRenameRequest* r, KilnItemsRenameDoneFn done, void*, uint64_t*, KilnItemsRenameResult*, bool*) {
    return validate_prefix(r, done);
}
template<class Fn>
struct PendingCallback {
    Fn done;
    void* user;
    KilnOwner owner;
    bool* caller_pending;
};
std::map<uint64_t, PendingCallback<KilnItemsGearDoneFn>> gear_callbacks;
std::map<uint64_t, PendingCallback<KilnItemsDoneFn>> give_callbacks;
KilnResult gear_write(KilnOwner owner, const KilnItemsGearRequest*, KilnItemsGearDoneFn done, void* user, uint64_t* out, bool* caller_pending) {
    if (done) gear_callbacks[11] = {done, user, owner, caller_pending};
    if (out) *out = 11;
    return KILN_OK;
}
KilnResult submit_give(bool, KilnOwner owner, const KilnItemsRequest*, KilnItemsDoneFn done, void* user, uint64_t* out, bool* caller_pending) {
    if (done) give_callbacks[12] = {done, user, owner, caller_pending};
    if (out) *out = 12;
    return KILN_OK;
}
template<class Map>
KilnResult cancel(Map& callbacks, uint64_t ticket) {
    return callbacks::cancel(callbacks, ticket) ? KILN_OK : KILN_ERR_NOT_FOUND;
}
template<class Map, class Result>
void deliver(Map& callbacks, const Result& r) {
    auto cb = callbacks.extract(r.ticket);
    if (cb) cb.mapped().done(&r, cb.mapped().user);
}
KilnResult gear_upgrade(KilnOwner, const KilnItemsUpgradeRequest*, KilnItemsUpgradeDoneFn, void*, uint64_t*, bool*) { return KILN_ERR_UNAVAILABLE; }
KilnResult scale_set(const KilnItemsGearScale* s) { return s && s->size < sizeof *s ? KILN_ERR_INVALID_ARGUMENT : KILN_ERR_UNAVAILABLE; }
int scale_reads = 0;
KilnResult scale_read(KilnEntity, uint32_t, KilnItemsGearScale*) { ++scale_reads; return KILN_ERR_UNAVAILABLE; }
StampTable& stamps() {
    static StampTable t;
    return t;
}
}  // namespace kitems

namespace {

struct Item {
    uint32_t stamp = 1;
    KilnItemId id = 0x1111;
    int32_t durability = 80, durability_max = 100;
    uint32_t level = 10;
    uint8_t available = 2, unlocked = 0;
    int32_t fuel = 0, fuel_max = 0;
    float power = 1, armor = 1;
};
struct Game {
    std::map<KilnEntity, Item> items;
    std::map<KilnEntity, std::vector<gi::SlotRow>> holders;
    std::deque<std::function<void()>> queue;  // kiln.items' program: runs at the game's step, answers in Pre
    uint64_t step = 1;
    int gear_writes = 0;
    bool gear_done_inline = false;
    uint32_t last_move_flags = 0;
    bool unread = false;  // a world's first moments: kiln.items has no item list yet
    static Game* of(void* u) { return static_cast<Game*>(u); }
    gi::Backend backend() {
        gi::Backend b;
        b.user = this;
        b.instance = [](void* u, KilnEntity e, uint32_t stamp, KilnItemsInstance* out) {
            auto it = of(u)->items.find(e);
            if (it == of(u)->items.end() || it->second.stamp != stamp) return false;
            const Item& i = it->second;
            out->entity = e, out->stamp = stamp, out->item = i.id;
            out->flags = KILN_ITEMS_INSTANCE_FOUND | KILN_ITEMS_INSTANCE_DURABILITY | KILN_ITEMS_INSTANCE_LEVEL | KILN_ITEMS_INSTANCE_PERKS;
            if (i.fuel_max) out->flags |= KILN_ITEMS_INSTANCE_FUEL;
            out->durability = i.durability, out->durability_max = i.durability_max, out->level = i.level;
            out->perks_available = i.available, out->perks_unlocked = i.unlocked, out->fuel = i.fuel, out->fuel_max = i.fuel_max;
            return true;
        };
        b.gear = [](void* u, KilnEntity e, uint32_t stamp, KilnItemsGearState* out) {
            auto it = of(u)->items.find(e);
            if (it == of(u)->items.end() || it->second.stamp != stamp) return false;
            out->flags = KILN_ITEMS_GEAR_HAS_PERKS | KILN_ITEMS_GEAR_HAS_LEVEL | KILN_ITEMS_GEAR_HAS_DURABILITY;
            out->available = it->second.available, out->rarity = static_cast<uint8_t>(it->second.available - 1);
            return true;
        };
        b.scale = [](void* u, KilnEntity e, uint32_t stamp, KilnItemsGearScale* out) {
            auto it = of(u)->items.find(e);
            if (it == of(u)->items.end() || it->second.stamp != stamp) return false;
            out->power = it->second.power, out->armor = it->second.armor;
            return true;
        };
        b.gear_write = [](void* u, const gi::GearChange& c, gi::DoneFn done, void* ctx) -> KilnResult {
            Game* g = of(u);
            ++g->gear_writes;
            g->queue.push_back([g, c, done, ctx] {
                gi::Done d;
                auto it = g->items.find(c.entity);
                if (it == g->items.end() || it->second.stamp != c.stamp) {
                    d.message = "the item is gone";
                    d.dropped = true;
                    return done(ctx, d);
                }
                Item& i = it->second;
                if (c.flags & gi::kDurabilitySet) i.durability = std::min(c.durability, i.durability_max), d.after = vi(i.durability);
                if (c.flags & KILN_ITEMS_GEAR_DURABILITY_MAX) i.durability_max = c.durability_max, d.after = vi(i.durability_max);
                if (c.flags & KILN_ITEMS_GEAR_LEVEL) i.level = c.level, d.after = vi(i.level);
                if (c.flags & KILN_ITEMS_GEAR_AVAILABLE) i.available = c.available, d.after = vi(i.available - 1);
                if (c.flags & KILN_ITEMS_GEAR_UNLOCKED) i.unlocked = c.unlocked, d.after = vi(i.unlocked);
                d.ok = true;
                done(ctx, d);
            });
            if (g->gear_done_inline) g->run();
            return KILN_OK;
        };
        b.fuel_set = [](void* u, KilnEntity e, int32_t units, gi::DoneFn done, void* ctx) -> KilnResult {
            Game* g = of(u);
            g->queue.push_back([g, e, units, done, ctx] {
                gi::Done d;
                auto it = g->items.find(e);
                if (it == g->items.end() || !it->second.fuel_max) {
                    d.message = "the item holds no water";
                    return done(ctx, d);
                }
                it->second.fuel = std::clamp(units, 0, it->second.fuel_max);
                d.ok = true;
                d.after = vi(it->second.fuel);
                done(ctx, d);
            });
            return KILN_OK;
        };
        b.equip = [](void* u, const KilnItemsEquipRequest&, gi::DoneFn done, void* ctx) -> KilnResult {
            Game* g = of(u);
            g->queue.push_back([done, ctx] {
                gi::Done d;
                d.ok = true;
                d.receipt = "{\"status\":\"done\"}";
                done(ctx, d);
            });
            return KILN_OK;
        };
        b.rename = [](void* u, const KilnItemsRenameRequest&, gi::DoneFn done, void* ctx) -> KilnResult {
            Game* g = of(u);
            g->queue.push_back([done, ctx] {
                gi::Done d;
                d.ok = true;
                d.receipt = "{\"status\":\"done\",\"changed\":true}";
                done(ctx, d);
            });
            return KILN_OK;
        };
        b.scale_set = [](void* u, const KilnItemsGearScale& s) -> KilnResult {
            auto it = of(u)->items.find(s.entity);
            if (it == of(u)->items.end() || it->second.stamp != s.stamp) return KILN_ERR_NOT_FOUND;
            it->second.power = s.power, it->second.armor = s.armor;
            return KILN_OK;
        };
        b.slots = [](void* u, KilnEntity h, std::vector<gi::SlotRow>* out) -> KilnResult {
            auto it = of(u)->holders.find(h);
            if (it == of(u)->holders.end()) return KILN_ERR_NOT_FOUND;
            *out = it->second;
            return KILN_OK;
        };
        b.give = [](void* u, const KilnItemsRequestEx& r, gi::DoneFn done, void* ctx) -> KilnResult {
            Game* g = of(u);
            if (!g->holders.count(r.base.entity)) return KILN_ERR_NOT_FOUND;
            g->queue.push_back([g, r, done, ctx] {
                g->holders[r.base.entity].push_back(gi::SlotRow{0x100000007ull, 3, r.base.item, r.base.count, 0, 0, false});
                gi::Done d;
                d.ok = true;
                d.receipt = "{\"status\":\"done\",\"given\":" + std::to_string(r.base.count) + "}";
                done(ctx, d);
            });
            return KILN_OK;
        };
        b.move = [](void* u, const KilnItemsMoveRequest& r, KilnItemId expect, gi::DoneFn done, void* ctx) -> KilnResult {
            Game* g = of(u);
            g->last_move_flags = r.flags;
            g->queue.push_back([g, r, expect, done, ctx] {
                gi::Done d;
                auto& from = g->holders[r.from];
                for (auto it = from.begin(); it != from.end(); ++it)
                    if (it->slot == r.slot && (!expect || it->item == expect)) {
                        g->holders[r.to].push_back(*it);
                        from.erase(it);
                        d.ok = true;
                        d.receipt = "{\"status\":\"done\",\"moved\":1}";
                        return done(ctx, d);
                    }
                d.message = "the slot does not hold the item";
                done(ctx, d);
            });
            return KILN_OK;
        };
        b.items_read = [](void* u) { return !of(u)->unread; };
        b.item_of = [](void* u, std::string_view id, KilnItemId* out) {
            if (of(u)->unread) return false;
            if (id == "game:wood") return *out = 0x2222, true;
            if (id == "game:sword") return *out = 0x1111, true;
            return false;
        };
        b.id_of = [](void*, KilnItemId item) -> std::string { return item == 0x2222 ? "game:wood" : item == 0x1111 ? "game:sword" : "game:item_x"; };
        b.step = [](void* u) { return of(u)->step; };
        return b;
    }
    void run() {
        auto q = std::move(queue);
        queue.clear();
        for (auto& f : q) f();
        ++step;
    }
};

ActionStore* g_store = nullptr;
Gate* g_gate = nullptr;
const KilnGateActionsInternalApi kActions = {
    {sizeof(KilnGateActionsInternalApi), KILN_GATE_ACTIONS_INTERNAL_VERSION},
    sizeof(KilnGateActionDesc),
    sizeof(KilnGateActionRecord),
    [](KilnOwner s, const KilnGateKindDesc* k, uint32_t f, const KilnGateActionDesc* a, uint32_t n) -> KilnResult {
        return g_store->register_actions(s, k, f, a, n);
    },
    [](const KilnGateActionRecord* r) -> KilnResult { return g_store->record(r); },
};
KilnGateInternalApi internal_table() {
    KilnGateInternalApi t{};
    t.header = {sizeof(KilnGateInternalApi), KILN_GATE_INTERNAL_VERSION};
    t.kind_desc_size = sizeof(KilnGateKindDesc);
    t.bind_write_size = sizeof(KilnGateBindWrite);
    t.register_kind = [](KilnOwner s, const KilnGateKindDesc* d, uint32_t* k, uint32_t* f) { return g_gate->register_kind(s, d, k, f); };
    t.unregister_kind = [](KilnOwner s, uint32_t k) { return g_gate->unregister_kind(s, k); };
    t.note = [](KilnOwner o, uint32_t f, const KilnGateKey* k, const KilnContentValue* b, const KilnContentValue* a, uint32_t kind, KilnStr s) {
        return g_gate->note(o, f, k, b, a, kind, s);
    };
    t.complete = [](uint64_t tk, const KilnGateResult* r) { return g_gate->complete(tk, r); };
    return t;
}

struct Fixture {
    Core core;
    std::unique_ptr<Gate> g;
    std::unique_ptr<ActionStore> store;
    KilnGateInternalApi table{};
    Game game;
    KilnOwner svc = 0;
    uint64_t step = 0;
    Fixture() {
        core.world_thread[0] = core.world_thread[1] = core.world_thread[2] = std::this_thread::get_id();
        g = std::make_unique<Gate>(core.env(), kiln::gate::Config());
        core.gate = g.get();
        g_gate = g.get();
        kiln::gate::ActionsEnv env;
        env.user = this;
        env.owner_label = [](void* u, KilnOwner o) {
            KilnGateOwnerInfo info{};
            info.size = sizeof info;
            const KilnResult rc = static_cast<Fixture*>(u)->g->owner_info(o, &info);
            return rc == KILN_OK || rc == KILN_ERR_REVOKED ? std::string(info.label) : std::string();
        };
        env.field_by_name = [](void* u, std::string_view r, std::string_view f) { return static_cast<Fixture*>(u)->g->field_by_name(r, f); };
        env.now_us = [](void*) -> uint64_t { return 1000; };
        env.log = [](void*, int, const char*) {};
        store = std::make_unique<ActionStore>(env);
        g_store = store.get();
        table = internal_table();
        svc = core.make("service:kiln-items");
        game.items[9120] = Item{7};
        game.holders[1] = {gi::SlotRow{0x100000001ull, 1, 0x1111, 1, 9120, 7, true}, gi::SlotRow{0x100000002ull, 2, 0x2222, 50, 0, 0, false}};
        game.holders[300] = {};
        std::string why;
        check(gi::start(&table, &kActions, svc, game.backend(), &why), "the binder registers itemState and inventoryState (" + why + ")");
    }
    ~Fixture() { gi::stop(); }
    void turn() { g->turn(KILN_WORLD_SERVER, ++step); }
    void tick() {
        turn();
        game.run();
    }
    KilnOwner mod(const std::string& id) { return core.make("mod:" + id); }
    uint64_t put(KilnOwner o, const std::string& ref, KilnContentValue v) {
        KilnGateWrite w = wr(0, KilnGateKey{}, v);
        w.ref = ks(ref);
        uint64_t t = 0;
        return g->write(o, &w, &t) == KILN_OK ? t : 0;
    }
    uint64_t act(KilnOwner o, const std::string& ref, const std::string& args) {
        KilnGateWrite w = wr(0, KilnGateKey{}, KilnContentValue{}, KILN_GATE_OP_SET, KILN_GATE_ACTION);
        w.ref = ks(ref);
        w.json = ks(args);
        uint64_t t = 0;
        return g->write(o, &w, &t) == KILN_OK ? t : 0;
    }
    std::string records() {
        size_t len = 0;
        store->records_json(nullptr, 0, &len);
        std::string s(len + 1, '\0');
        store->records_json(s.data(), s.size(), &len);
        s.resize(len);
        return s;
    }
};

void test_keys() {
    KilnEntity e = 0;
    uint32_t s = 0;
    check(gi::parse_item("ie:9120.7", &e, &s) && e == 9120 && s == 7, "ie:<entity>.<stamp>");
    check(!gi::parse_item("ie:9120", &e, &s) && !gi::parse_item("ie:0.1", &e, &s) && !gi::parse_item("e:1.1", &e, &s), "malformed item keys");
    check(gi::parse_holder("h:4711", &e) && e == 4711 && !gi::parse_holder("h:", &e), "h:<entity>");
    check(gi::parse_holder("e:4711", &e) && e == 4711 && gi::parse_holder("e:12.5", &e) && e == 12, "e:<entity> names the holder too (GateKey.Of(EntityId))");
    const unsigned long long serial = (2ull << 60) | 7ull;  // Kiln.Items' stamp 7 as an ItemInstanceRef's serial
    check(gi::parse_item("ie:9120." + std::to_string(serial), &e, &s) && e == 9120 && s == 7, "GateKey.Of(ItemInstanceRef)'s serial is the stamp");
}

void test_coalesced_durability_completion() {
    Fixture f;
    const auto a = f.mod("a"), b = f.mod("b");
    std::vector<uint64_t> a_notices, b_notices;
    auto hear = [](const KilnGateResult* r, KilnStr, void* ctx) {
        static_cast<std::vector<uint64_t>*>(ctx)->push_back(r->ticket);
    };
    KilnHandle a_sub = 0, b_sub = 0;
    f.g->subscribe(a, 1u << KILN_GATE_DROPPED, hear, &a_notices, &a_sub);
    f.g->subscribe(b, 1u << KILN_GATE_DROPPED, hear, &b_notices, &b_sub);
    const auto first = f.put(a, "itemState[ie:9120.7].durability", vi(55));
    const auto second = f.put(b, "itemState[ie:9120.7].durability", vi(50));
    f.turn();
    check(f.game.gear_writes == 1, "same-turn durability writes share a single backend operation");
    for (const auto ticket : {first, second})
        check(res(*f.g, ticket).outcome == KILN_GATE_PENDING, "each durability ticket waits for Items");
    f.game.items.erase(9120);
    f.game.run();
    for (const auto ticket : {first, second}) {
        const auto r = res(*f.g, ticket);
        check(r.ticket == ticket && r.outcome == KILN_GATE_DROPPED && (r.flags & KILN_GATE_RESULT_SAME_TURN) &&
                  has(r.reason, "the item is gone"), "each caller receives the backend's stale-item result");
    }

    f.turn();
    check(a_notices == std::vector<uint64_t>{first} && b_notices == std::vector<uint64_t>{second},
          "each owner hears exactly one completion for its ticket");

    f.game.items[9120] = Item{7};
    f.game.gear_done_inline = true;
    const auto third = f.put(a, "itemState[ie:9120.7].durability", vi(110));
    const auto fourth = f.put(b, "itemState[ie:9120.7].durability", vi(120));
    f.turn();
    for (const auto ticket : {third, fourth}) {
        const auto r = res(*f.g, ticket);
        check(r.ticket == ticket && r.outcome == KILN_GATE_CLAMPED && r.after.i == 100 &&
                  (r.flags & KILN_GATE_RESULT_SAME_TURN), "a callback before submit returns completes both tickets");
    }
}

void test_item_transaction() {
    Fixture f;
    const KilnOwner mod = f.mod("gear");
    KilnGateWrite scale = wr(0, {}, vf(2)), durability = wr(0, {}, vi(20));
    scale.ref = ks("itemState[ie:9120.7].powerScale");
    durability.ref = ks("itemState[ie:9120.7].durability");
    uint64_t p = 0, d = 0, batch = 0;
    f.g->txn_begin(mod, &scale.txn);
    durability.txn = scale.txn;
    f.g->write(mod, &scale, &p);
    f.g->write(mod, &durability, &d);
    f.g->txn_commit(mod, scale.txn, &batch);
    f.turn();
    check(f.game.queue.empty() && f.game.gear_writes == 0, "txn: no deferred gear work submitted");
    ++f.game.items[9120].stamp;  // any submitted gear write would be dropped
    f.game.run();
    check(f.game.items[9120].power == 1 && f.game.items[9120].durability == 80 &&
          res(*f.g, batch).outcome == KILN_GATE_REFUSED && res(*f.g, p).outcome == KILN_GATE_REFUSED &&
          res(*f.g, d).outcome == KILN_GATE_REFUSED, "txn: deferred refusal leaves both values unchanged");
    --f.game.items[9120].stamp;
    f.g->txn_begin(mod, &scale.txn);
    f.g->write(mod, &scale, &p);
    f.g->txn_commit(mod, scale.txn, &batch);
    f.turn();
    check(res(*f.g, batch).outcome == KILN_GATE_APPLIED && f.game.items[9120].power == 2,
          "txn: the synchronous item scale can still commit");
}

void test_item_values() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    KilnGateField fd{};
    fd.size = sizeof fd;
    KilnGateKey key{};
    f.g->resolve(ks("itemState[ie:9120.7].durability"), &fd, &key);
    KilnContentValue v{};
    check(f.g->read(m, fd.id, &key, &v) == KILN_OK && v.i == 80, "a read: the item's durability (80)");
    const uint64_t t = f.put(m, "itemState[ie:9120.7].durability", vi(50));
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_PENDING, "a durability write is a kiln.items gear write: PENDING");
    f.game.run();
    const KilnGateResult r = res(*f.g, t);
    check(r.outcome == KILN_GATE_APPLIED && r.after.i == 50 && f.game.items[9120].durability == 50, "APPLIED when the program ran it (50)");
    // the game keeps durability within its maximum (100): the write completes CLAMPED with the kept value (review of G8)
    const uint64_t tc = f.put(m, "itemState[ie:9120.7].durability", vi(500));
    f.turn();
    f.game.run();
    const KilnGateResult rc = res(*f.g, tc);
    check(rc.outcome == KILN_GATE_CLAMPED && rc.after.i == 100 && f.game.items[9120].durability == 100,
          "durability 500 past its maximum (100): CLAMPED with the kept value 100 (outcome " + std::to_string(rc.outcome) + ")");
    const uint64_t tb = f.put(m, "itemState[ie:9120.7].durability", vi(50));
    f.tick();
    check(res(*f.g, tb).outcome == KILN_GATE_APPLIED && f.game.items[9120].durability == 50, "back to 50");
    // a min hold: the game wears it, the next turn restores it (once while the write is on its way)
    KilnGateHold h = hd(0, KilnGateKey{}, KILN_GATE_MIN, vi(60));
    h.ref = ks("itemState[ie:9120.7].durability");
    KilnHandle hh = 0;
    check(f.g->hold(m, &h, &hh, nullptr) == KILN_OK && hh, "a min hold of the durability");
    f.tick();
    check(f.game.items[9120].durability == 60, "the hold raised it to 60");
    f.game.items[9120].durability = 40;  // the game wears it
    const int before = f.game.gear_writes;
    f.turn();
    f.turn();
    check(f.game.gear_writes == before + 1, "one write while it is on its way");
    f.game.run();
    check(f.game.items[9120].durability == 60 && has(journal(*f.g, "itemState[ie:9120.7].durability"), "\"game\""),
          "the game's wear is journaled and the hold restored 60");
    f.g->release(m, hh, KILN_GATE_REMOVAL_KEEP);
    f.tick();
    // rarity, level, scales
    const uint64_t tr = f.put(m, "itemState[ie:9120.7].rarity", vi(3));
    f.tick();
    check(res(*f.g, tr).outcome == KILN_GATE_APPLIED && f.game.items[9120].available == 4, "rarity 3 is four enhancement slots");
    const uint64_t ts = f.put(m, "itemState[ie:9120.7].powerScale", vf(1.5));
    f.turn();
    check(res(*f.g, ts).outcome == KILN_GATE_APPLIED && f.game.items[9120].power == 1.5f, "a power scale is set at once (1.5)");
    const uint64_t tl = f.put(m, "itemState[ie:9120.7].level", vi(15));
    f.tick();
    check(res(*f.g, tl).outcome == KILN_GATE_APPLIED && f.game.items[9120].level == 15, "level is proven and writes (15)");
    const uint64_t te = f.put(m, "itemState[ie:9120.7].enhancements", vi(2));
    f.tick();
    check(res(*f.g, te).outcome == KILN_GATE_APPLIED && f.game.items[9120].unlocked == 2, "enhancements is proven and writes (2)");
    const uint64_t ta = f.put(m, "itemState[ie:9120.7].armourScale", vf(2.0));
    f.turn();
    check(res(*f.g, ta).outcome == KILN_GATE_APPLIED && f.game.items[9120].armor == 2.0f, "armourScale is proven and writes (2.0)");
    f.game.items[9120].fuel_max = 128;
    const uint64_t tf = f.put(m, "itemState[ie:9120.7].fuel", vi(64));
    f.tick();
    check(res(*f.g, tf).outcome == KILN_GATE_APPLIED && f.game.items[9120].fuel == 64, "fuel is proven and writes (64)");
    // read-only and stale keys
    const KilnGateResult rgem = res(*f.g, f.put(m, "itemState[ie:9120.7].gem", vi(1)));
    check(rgem.outcome == KILN_GATE_REFUSED && (has(rgem.reason, "gate:read_only") || has(rgem.reason, "gate:unproven")), "gem is not written");
    f.game.items[9120].stamp = 8;  // the id names another item entity now
    const uint64_t tg = f.put(m, "itemState[ie:9120.7].level", vi(12));
    f.turn();
    const KilnGateResult rg = res(*f.g, tg);
    check(rg.outcome == KILN_GATE_DROPPED && has(rg.reason, "gate:stale_key"), std::string("a stale stamp: DROPPED gate:stale_key (") + rg.reason + ")");
}

void test_cancelled_legacy_callbacks(bool by_owner) {
    namespace front = kiln::gate_items_front;
    Fixture f;
    const KilnOwner owner = f.mod("old");
    KilnItemsGearRequest gear{};
    gear.size = sizeof gear;
    gear.flags = KILN_ITEMS_GEAR_DURABILITY_REPAIR;
    gear.entity = 9120;
    gear.stamp = 7;
    int calls = 0;
    auto caller = [](const KilnItemsGearResult*, void* user) { ++*static_cast<int*>(user); };
    uint64_t ticket = 0;
    check(front::gear_write(owner, &gear, caller, &calls, &ticket) == KILN_OK && ticket, "gear write queued");
    if (by_owner) kitems::callbacks::cancel_owner(kitems::gear_callbacks, owner);
    else check(kitems::cancel(kitems::gear_callbacks, ticket) == KILN_OK, "gear callback cancelled");
    check(kitems::cancel(kitems::gear_callbacks, ticket) == KILN_ERR_NOT_FOUND, "a second cancel finds no caller");
    KilnItemsGearResult r{};
    r.ticket = ticket, r.size = sizeof r, r.status = KILN_ITEMS_GEAR_DONE, r.entity = 9120, r.stamp = 7;
    r.changed = KILN_ITEMS_GEAR_CHANGED_DURABILITY;
    r.before.durability = 80, r.after.durability = 100, r.before.durability_max = r.after.durability_max = 100;
    f.game.items[9120].durability = 100;
    kitems::deliver(kitems::gear_callbacks, r);
    f.turn();
    check(calls == 0, "cancelled gear callback stayed silent");
    const auto cell = nlohmann::json::parse(journal(*f.g, "itemState[ie:9120.7].durability"));
    const auto writers = cell.value("writers", nlohmann::json::array());
    check(writers.size() == 1 && writers[0]["who"] == "old" && writers[0]["writes"] == 1, "one owner row for the gear write");
    KilnItemsRequest give{};
    give.size = sizeof give, give.entity = 1, give.item = 0x2222, give.count = 3;
    check(front::give(false, owner, &give, nullptr, nullptr, &ticket, &kitems::submit_give) == KILN_OK, "callback-free give queued");
    check(kitems::cancel(kitems::give_callbacks, ticket) == KILN_ERR_NOT_FOUND, "callback-free give has nothing to cancel");
    KilnItemsResult result{};
    result.size = sizeof result, result.ticket = ticket, result.entity = 1, result.status = KILN_ITEMS_DONE, result.done = result.requested = 3;
    kitems::deliver(kitems::give_callbacks, result);
    check(has(f.records(), "\"action\":\"inventoryState.give\""), "the callback-free give was recorded");
    f.core.revoke(owner);
    for (int i = 0; i < 3; ++i) f.tick();
    check(f.game.items[9120].durability == 80, "owner removal restored durability after callback cancellation");
}
void test_old_api_and_revert() {
    Fixture f;
    const KilnOwner old = f.mod("old");
    KilnItemsGearResult r{};
    r.size = sizeof r, r.status = KILN_ITEMS_GEAR_DONE, r.entity = 9120, r.stamp = 7, r.changed = KILN_ITEMS_GEAR_CHANGED_DURABILITY;
    r.before.durability = 80, r.after.durability = 95, r.before.durability_max = r.after.durability_max = 100;
    f.game.items[9120].durability = 95;  // what the old gear_write did
    gi::gear_done(old, r, "Gear.Repair");
    f.turn();
    check(has(journal(*f.g, "itemState[ie:9120.7].durability"), "\"who\":\"old\""), "an old gear write is a journaled ONCE of its mod");
    f.core.revoke(old);
    f.tick();
    f.tick();
    f.tick();
    check(f.game.items[9120].durability == 80, "its removal puts the durability back (80): " + std::to_string(f.game.items[9120].durability));
    // an old give: a noted action, never journaled
    gi::action_done(old, gi::Act::Give, 1, "{\"item\":\"game:wood\",\"count\":5}", "{\"status\":\"done\",\"given\":5}", true, {}, "Items.Give");
    check(has(f.records(), "\"action\":\"inventoryState.give\""), "an old Items.Give is a noted action (records)");
}

void test_inventory() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    char buf[1024] = {};
    size_t len = 0;
    check(f.g->read_json(m, ks("inventoryState[h:1].slots"), buf, sizeof buf, &len) == KILN_OK, "the slots view reads");
    const std::string s(buf, len);
    check(has(s, "\"item\":\"game:sword\"") && has(s, "\"itemState\":\"ie:9120.7\"") && has(s, "\"equipped\":true") && has(s, "\"count\":50"),
          "slots: Kiln ids, counts, the gear's itemState key, equipped: " + s);
    const uint64_t t = f.act(m, "inventoryState[h:1].give", R"({"item":"game:wood","count":5})");
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_PENDING, "give is PENDING until kiln.items' program ran it");
    f.game.run();
    check(res(*f.g, t).outcome == KILN_GATE_APPLIED, "then APPLIED");
    char rb[256] = {};
    check(f.store->receipt_json(t, rb, sizeof rb, &len) == KILN_OK && has(std::string(rb, len), "\"given\":5"), "its receipt: given 5");
    check(has(f.records(), "\"who\":\"m\""), "the call is recorded under its mod");
    const uint64_t tu = f.act(m, "inventoryState[h:1].give", R"({"item":"game:nothing"})");
    f.turn();
    check(res(*f.g, tu).outcome == KILN_GATE_REFUSED && has(res(*f.g, tu).reason, "no item game:nothing"), "an unknown item id: refused");
    // before the item list is read no id can be looked up: that is said, not "no such item"
    f.game.unread = true;
    const uint64_t te = f.act(m, "inventoryState[h:1].give", R"({"item":"game:wood","count":1})");
    f.turn();
    const KilnGateResult early = res(*f.g, te);  // once: a finished result is kept for two reads
    check(early.outcome == KILN_GATE_REFUSED && has(early.reason, "gate:unavailable: ") && has(early.reason, "not read yet") &&
              !has(early.reason, "no item game:wood"),
          "an id given before the items are read: unavailable, not unknown: " + std::string(early.reason));
    f.game.unread = false;
    const uint64_t tm = f.act(m, "inventoryState[h:1].move", R"({"from":4294967298,"to":300,"item":"game:wood","actionBar":true})");
    f.tick();
    check(res(*f.g, tm).outcome == KILN_GATE_APPLIED && f.game.holders[300].size() == 1, "move: the wood stack went to holder 300");
    check((f.game.last_move_flags & KILN_ITEMS_MOVE_ACTIONBAR) && !(f.game.last_move_flags & KILN_ITEMS_MOVE_EQUIPPED),
          "move: actionBar asks kiln.items for KILN_ITEMS_MOVE_ACTIONBAR");
    const uint64_t ts = f.act(m, "inventoryState[h:1].move", R"({"from":4294967298,"to":1})");
    f.turn();
    check(res(*f.g, ts).outcome == KILN_GATE_REFUSED, "move into the same holder: refused");
    const uint64_t teq = f.act(m, "inventoryState[h:1].equip", R"({"slot":4294967297})");
    f.tick();
    check(res(*f.g, teq).outcome == KILN_GATE_APPLIED, "equip is proven and runs through kiln.items");
    const uint64_t tun = f.act(m, "inventoryState[h:1].unequip", R"({"equipmentSlot":0})");
    f.tick();
    check(res(*f.g, tun).outcome == KILN_GATE_APPLIED, "unequip is proven and runs through kiln.items");
    const uint64_t trn = f.act(m, "inventoryState[h:300].rename", R"({"text":"Tools"})");
    f.tick();
    check(res(*f.g, trn).outcome == KILN_GATE_APPLIED, "rename is proven and runs through kiln.items");
    const KilnGateResult rs = res(*f.g, f.put(m, "inventoryState[h:1].slots", vi(1)));
    check(rs.outcome == KILN_GATE_REFUSED, std::string("the slots view is not written: ") + rs.reason);
}

// A submit from another thread can overlap the tick's result delivery.
int g_caller_done = 0;
void KILN_CALL caller_done(const KilnItemsResult*, void*) { ++g_caller_done; }
KilnResult submit_answers_at_once(bool, KilnOwner owner, const KilnItemsRequest* r, KilnItemsDoneFn done, void* user, uint64_t* out, bool* caller_pending) {
    KilnItemsResult res{};
    res.size = sizeof res, res.ticket = 4242, res.entity = r->entity, res.status = KILN_ITEMS_DONE, res.done = r->count, res.requested = r->count;
    kitems::give_callbacks[res.ticket] = {done, user, owner, caller_pending};
    kitems::deliver(kitems::give_callbacks, res);
    if (out) *out = 4242;
    return KILN_OK;
}
void test_refused_equip_tickets() {
    namespace front = kiln::gate_items_front;
    Fixture f;
    const KilnOwner owner = f.mod("old");
    KilnItemsEquipRequest equip{};
    equip.size = sizeof equip;
    uint64_t ticket = 17;
    check(front::equip(owner, &equip, nullptr, nullptr, &ticket) == KILN_ERR_INVALID_ARGUMENT && ticket == 0,
          "refused equip clears the caller's ticket");
    KilnItemsGiveEquipRequest both{};
    both.size = sizeof both;
    ticket = 17;
    check(front::give_equip(owner, &both, nullptr, nullptr, &ticket) == KILN_ERR_INVALID_ARGUMENT && ticket == 0,
          "refused give-equip clears the caller's ticket");
}
void test_short_legacy_requests() {
    namespace front = kiln::gate_items_front;
    Fixture f;
    const KilnOwner owner = f.mod("old");
    // All objects have full backing storage. Only the size word belongs to the declared prefix.
    KilnItemsRequest give{};
    give.size = sizeof give.size;
    auto submit = [](bool, KilnOwner, const KilnItemsRequest* r, KilnItemsDoneFn done, void*, uint64_t*, bool*) {
        return kitems::validate_prefix(r, done);
    };
    for (bool take : {false, true})
        check(front::give(take, owner, &give, nullptr, nullptr, nullptr, submit) == KILN_ERR_INVALID_ARGUMENT, "short give/take");
    KilnItemsMoveRequest move{};
    move.size = sizeof move.size;
    auto move_submit = [](KilnOwner, const KilnItemsMoveRequest* r, KilnItemsMoveDoneFn done, void*, uint64_t*, bool*) {
        return kitems::validate_prefix(r, done);
    };
    check(front::move(owner, &move, nullptr, nullptr, nullptr, move_submit) == KILN_ERR_INVALID_ARGUMENT, "short move");
    KilnItemsEquipRequest equip{};
    equip.size = sizeof equip.size;
    check(front::equip(owner, &equip, nullptr, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT, "short equip");
    KilnItemsGiveEquipRequest both{};
    both.size = sizeof both.size;
    check(front::give_equip(owner, &both, nullptr, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT, "short give-equip");
    KilnItemsRenameRequest rename{};
    rename.size = sizeof rename.size;
    check(front::rename(owner, &rename, nullptr, nullptr, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT, "short rename");
    KilnItemsGearScale scale{};
    scale.size = sizeof scale.size;
    const int reads = kitems::scale_reads;
    check(front::gear_scale(owner, &scale) == KILN_ERR_INVALID_ARGUMENT && kitems::scale_reads == reads, "short scale skips the before read");
}
void test_front_callback_before_return() {
    Fixture f;
    const KilnOwner old = f.mod("old");
    KilnItemsRequest r{};
    r.size = sizeof r, r.entity = 1, r.item = 0x2222, r.count = 3;
    uint64_t t = 0;
    const KilnResult rc = kiln::gate_items_front::give(false, old, &r, &caller_done, nullptr, &t, &submit_answers_at_once);
    check(rc == KILN_OK && t == 4242 && g_caller_done == 1, "a give answered before submit returned: the caller's callback ran once");
    check(kitems::cancel(kitems::give_callbacks, t) == KILN_ERR_NOT_FOUND, "a delivered give has no callback to cancel");
    check(has(f.records(), "\"action\":\"inventoryState.give\""), "and the give is a noted action");
}

}  // namespace

// INT3b (the lab's INT3a 54d86994 step: a durability pin of 434 above its maximum 284 counted ~60 game changes a second and sent
// its value again at every check): kiln.items answered a hold's write APPLIED (a hold has no ticket, so the gear write's CLAMPED
// never reached the Gate), and the game kept its maximum. A hold above the item's maximum is answered CLAMPED at once with the
// maximum, which is what is written: the Gate keeps that value, so the checks neither count a game change nor send it again.
void test_int3b_hold_above_max() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    KilnGateHold h = hd(0, KilnGateKey{}, KILN_GATE_PIN, vi(500));
    h.ref = ks("itemState[ie:9120.7].durability");
    KilnHandle hh = 0;
    uint64_t ht = 0;
    check(f.g->hold(m, &h, &hh, &ht) == KILN_OK && hh, "a pin of the durability at 500 (its maximum is 100)");
    f.tick();
    check(f.game.items[9120].durability == 100, "the game keeps its maximum (100)");
    check(res(*f.g, ht).outcome == KILN_GATE_CLAMPED, "the pin's ticket is CLAMPED (outcome " + std::to_string(res(*f.g, ht).outcome) + ")");
    const int writes = f.game.gear_writes;
    const auto st0 = f.g->stats(KILN_WORLD_SERVER);
    for (int i = 0; i < 12; ++i) f.tick();
    const auto st1 = f.g->stats(KILN_WORLD_SERVER);
    check(st1.hold_checks > st0.hold_checks, "the pin is checked at every turn");
    check(st1.game_changes == st0.game_changes, "the kept maximum is no game change (" + std::to_string(st1.game_changes - st0.game_changes) + " counted)");
    check(f.game.gear_writes == writes, "the pin is not sent again while the game keeps 100 (" + std::to_string(f.game.gear_writes - writes) + " writes)");
    // the maximum is raised: the pin reaches its value again (review-int3a's ask again within 64 steps)
    f.game.items[9120].durability_max = 600;
    for (int i = 0; i < 70; ++i) f.tick();
    check(f.game.items[9120].durability == 500, "the maximum raised to 600: the pin's 500 (durability " + std::to_string(f.game.items[9120].durability) + ")");
    f.g->release(m, hh, KILN_GATE_REMOVAL_KEEP);
    f.tick();
}

// gate_host.h over this test's Gate (what gate_service.cpp does in kiln-core), for the saved records' adapter
namespace kiln::gate {
void for_each_record(uint32_t w, bool saved_only, const std::function<void(const Record&)>& fn) { g_gate->for_each_record(w, saved_only, fn); }
KilnResult persist_key(uint32_t f, const KilnGateKey& k, std::string* out) { return g_gate->persist_key(f, k, out); }
KilnResult match_key(uint32_t f, std::string_view p, KilnGateKey* out) { return g_gate->match_key(f, p, out); }
int32_t key_alive(uint32_t f, const KilnGateKey& k) { return g_gate->key_alive(f, k); }
uint32_t field_by_name(std::string_view r, std::string_view f) { return g_gate->field_by_name(r, f); }
uint32_t field_by_lock_id(std::string_view r, uint32_t id) { return g_gate->field_by_lock_id(r, id); }
uint32_t field_flags(uint32_t f) { return g_gate->field_flags(f); }
ModState mod_state(std::string_view mod) { return g_gate->mod_state(mod); }
std::optional<ModState> hosted_state(std::string_view mod) { return g_gate->hosted_state(mod); }
KilnResult restore(const Record& r, std::string* why) { return g_gate->restore(r, why); }
KilnResult remove_absent(const Record& r) { return g_gate->remove_absent(r); }
void report_unmatched(std::string_view r, std::string_view k, std::string_view m, std::string_view why) { g_gate->report_unmatched(r, k, m, why); }
void set_away(AwayFn fn) { Gate::set_away(fn); }
void set_record_keys(RecordKeyFn fn) { Gate::set_record_keys(fn); }
KilnResult rekey(uint32_t w, const KilnGateKey& from, const KilnGateKey& to) { return g_gate->rekey(w, from, to); }
}  // namespace kiln::gate

namespace {
namespace gs = kiln::gate_save;

// Kiln.Saves' item keys (GateKeys.cs, InstanceStore.Gate.cs), standing in: an item is its instance record ("i:<record id>");
// after a restart the record waits until InstanceData found the item again, then names the item's new entity and stamp
struct ItemKeys final : gs::Host {
    std::map<std::pair<uint64_t, uint64_t>, std::string> records;  // the live key (entity, serial) -> its record id
    std::map<std::string, std::pair<gs::Match, gs::Key>> now;      // a record id -> where it is now
    bool persist(const std::string&, const gs::Key& live, std::string& text) override {
        const auto it = live.kind == KILN_GATE_KEY_ITEM ? records.find({live.a, live.b}) : records.end();
        if (it == records.end()) return false;
        text = "i:" + it->second;
        return true;
    }
    gs::Match match(const std::string&, const std::string& text, gs::Key& live, std::string&) override {
        if (text.rfind("i:", 0) != 0) return gs::Match::NoMatcher;
        const auto it = now.find(text.substr(2));
        if (it == now.end()) return gs::Match::Unmatched;
        live = it->second.second;
        return it->second.first;
    }
    gs::OwnerState owner_state(const std::string&) override { return gs::OwnerState::Unknown; }  // the order rows decide
};

// G8p: a mod's hold and an uninstalled mod's once write on a sword are saved with the world under the sword's record, and
// after a restart, where the sword is another entity with another stamp, they come back once InstanceData has found it
void test_saved_with_the_world() {
    const uint64_t serial7 = (2ull << 60) | 7, serial3 = (2ull << 60) | 3;  // Kiln.Items' stamps as GateKey.Of(ItemInstanceRef) has them
    ItemKeys keys;
    keys.records[{9120, serial7}] = "5f1c09aa31d2e0b4";
    std::vector<std::pair<std::string, std::string>> staged;
    {
        Fixture f;
        f.g->set_mod_order(ks(R"([{"mod":"m","gate":1,"state":"loaded"},{"mod":"gone","gate":1,"state":"loaded"}])"));
        const KilnOwner m = f.mod("m"), gone = f.mod("gone");
        f.game.items[9120].durability = 40;
        KilnGateHold h = hd(0, KilnGateKey{}, KILN_GATE_MIN, vi(60));
        h.ref = ks("itemState[ie:9120.7].durability");
        KilnHandle hh = 0;
        check(f.g->hold(m, &h, &hh, nullptr) == KILN_OK, "save: m holds the sword's durability at 60 or more");
        const uint64_t t = f.put(gone, "itemState[ie:9120.7].rarity", vi(3));
        f.tick();
        f.tick();
        check(f.game.items[9120].durability == 60 && f.game.items[9120].available == 4 && res(*f.g, t).outcome == KILN_GATE_APPLIED,
              "save: the hold raised it to 60, gone's rarity 3 applied");
        gs::HostCore hc;
        gs::Engine e(hc, keys);
        e.set_kiln("test");
        staged = e.stage(3011, 0);
        const gs::Bundle b = staged.size() == 1 ? gs::decode(staged[0].second).bundle : gs::Bundle{};
        bool hold = false, once = false;
        for (const gs::Record& r : b.records) {
            hold |= r.key == "i:5f1c09aa31d2e0b4" && r.owner == "m" && r.kind == gs::Kind::Hold && r.name == "durability" && r.lo.i == 60;
            once |= r.key == "i:5f1c09aa31d2e0b4" && r.owner == "gone" && r.kind == gs::Kind::Once && r.name == "rarity" && r.last.i == 3 &&
                    r.base.i == 1;
        }
        check(staged.size() == 1 && staged[0].first == "itemState" && hold && once,
              "save: the hold and the once write are staged under the sword's record (i:<record id>)");
    }
    {
        Fixture f;  // the restart: the sword is entity 9500 with stamp 3; the game's save kept rarity 3 and durability 30
        f.game.items.erase(9120);
        f.game.items[9500] = Item{3};
        f.game.items[9500].durability = 30, f.game.items[9500].available = 4;
        f.g->set_mod_order(ks(R"([{"mod":"m","gate":1,"state":"loaded"}])"));  // gone is not installed now
        keys.now["5f1c09aa31d2e0b4"] = {gs::Match::Waiting, gs::Key{}};  // its holder has not streamed in yet
        gs::HostCore hc;
        gs::Engine e(hc, keys);
        e.load(staged, 3011, 0);
        f.tick();
        f.tick();
        check(f.game.items[9500].durability == 30 && f.game.items[9500].available == 4 && e.carried() == 2,
              "restart: while the record waits for its item nothing is applied, and both records are kept");
        keys.now["5f1c09aa31d2e0b4"] = {gs::Match::Matched, gs::Key{KILN_GATE_KEY_ITEM, 9500, serial3}};
        e.pump(1000);
        for (int i = 0; i < 4; ++i) f.tick();
        check(f.game.items[9500].durability == 60, "restart: found: m's hold is re-armed on the sword's new entity and stamp");
        check(f.game.items[9500].available == 2, "restart: gone is not installed: its rarity is reverted on the sword (compare-before-write)");
        f.game.items[9500].durability = 20;  // the game wears it
        for (int i = 0; i < 3; ++i) f.tick();
        check(f.game.items[9500].durability == 60 && e.carried() == 0, "restart: ... and the re-armed hold restores it");
    }
}

// review of G8p: Kiln.Saves' word on an item key the binder says names nothing now (gate_host.h set_away), standing in: the
// items whose instance record waits for their player (the player left with them)
std::set<std::pair<uint64_t, uint64_t>> g_away;
int32_t away_of(std::string_view registry, const KilnGateKey& k) {
    return registry == "itemState" && k.kind == KILN_GATE_KEY_ITEM && g_away.count({k.a, k.b}) ? KILN_GATE_KEY_AWAY : KILN_GATE_KEY_GONE;
}
bool held(Gate& g, uint64_t entity, uint64_t serial, const std::string& mod) {
    bool found = false;
    g.for_each_record(KILN_WORLD_SERVER, true, [&](const kiln::gate::Record& r) {
        found |= r.hold && r.mod == mod && r.key.kind == KILN_GATE_KEY_ITEM && r.key.a == entity && r.key.b == serial;
    });
    return found;
}
KilnGateKey item(uint64_t entity, uint64_t serial) { return KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ITEM, entity, serial}; }

// A hold on an item a player carries survives the player's leave: the item entity goes (the binder: GONE), Kiln.Saves keeps
// its record waiting (AWAY), so the hold stays armed and is saved under the record; when the player is back in the session
// and Kiln.Saves found the sword again as another entity, the hold moves to it (rekey) and holds it, and the mod's own hold
// handle still releases it. A destroyed item (Kiln.Saves keeps nothing of it) still loses its hold.
void test_leave_and_back() {
    const uint64_t serial7 = (2ull << 60) | 7, serial3 = (2ull << 60) | 3, serial5 = (2ull << 60) | 5;
    Gate::set_away(&away_of);
    g_away.clear();
    ItemKeys keys;
    keys.records[{9120, serial7}] = "5f1c09aa31d2e0b4";
    Fixture f;
    f.g->set_mod_order(ks(R"([{"mod":"m","gate":1,"state":"loaded"}])"));
    const KilnOwner m = f.mod("m");
    f.game.items[9120].durability = 40;
    KilnGateHold h = hd(0, KilnGateKey{}, KILN_GATE_MIN, vi(60));
    h.ref = ks("itemState[ie:9120.7].durability");
    KilnHandle hh = 0;
    check(f.g->hold(m, &h, &hh, nullptr) == KILN_OK, "leave: m holds the sword's durability at 60 or more");
    f.tick();
    f.tick();
    check(f.game.items[9120].durability == 60, "leave: the hold raised it to 60");
    f.game.items.erase(9120);  // the player leaves with the sword: its entity goes
    g_away.insert({9120, serial7});  // Kiln.Saves keeps the sword's record waiting for the character
    for (int i = 0; i < 3; ++i) f.tick();
    check(held(*f.g, 9120, serial7, "m"), "leave: the hold stays armed while Kiln.Saves keeps the sword's record waiting (AWAY)");
    std::vector<std::pair<std::string, std::string>> staged;
    {
        gs::HostCore hc;
        gs::Engine e(hc, keys);
        e.set_kiln("test");
        staged = e.stage(3012, 0);
    }
    bool saved = false;
    if (staged.size() == 1)
        for (const gs::Record& r : gs::decode(staged[0].second).bundle.records)
            saved |= r.key == "i:5f1c09aa31d2e0b4" && r.owner == "m" && r.kind == gs::Kind::Hold && r.name == "durability" && r.lo.i == 60;
    check(saved, "leave: ... and a save (the server's stop) stages it under the sword's record (i:<record id>)");

    // the player is back in the same session: the sword is entity 9500 with stamp 3, and the game wore it to 30 meanwhile
    f.game.items[9500] = Item{3};
    f.game.items[9500].durability = 30;
    check(f.g->rekey(KILN_WORLD_SERVER, item(9120, serial7), item(9500, serial3)) == KILN_OK, "back: Kiln.Saves found the sword again");
    g_away.clear();
    for (int i = 0; i < 3; ++i) f.tick();
    check(f.game.items[9500].durability == 60 && held(*f.g, 9500, serial3, "m") && !held(*f.g, 9120, serial7, "m"),
          "back: the hold moved to the sword's new entity and stamp, and holds it");
    f.game.items[9500].durability = 20;  // the game wears it
    for (int i = 0; i < 2; ++i) f.tick();
    check(f.game.items[9500].durability == 60, "back: ... and keeps holding it");
    check(f.g->release(m, hh, KILN_GATE_REMOVAL_KEEP) == KILN_OK, "back: the mod's own hold handle still names the hold");
    for (int i = 0; i < 2; ++i) f.tick();
    check(!held(*f.g, 9500, serial3, "m"), "back: ... and releases it");

    // a destroyed item: Kiln.Saves keeps nothing of it (GONE): its hold is dropped, as before
    f.game.items[9600] = Item{5};
    f.game.items[9600].durability = 50;
    KilnGateHold h2 = hd(0, KilnGateKey{}, KILN_GATE_MIN, vi(70));
    h2.ref = ks("itemState[ie:9600.5].durability");
    KilnHandle hh2 = 0;
    check(f.g->hold(m, &h2, &hh2, nullptr) == KILN_OK, "destroyed: m holds another sword's durability");
    f.tick();
    f.tick();
    check(f.game.items[9600].durability == 70 && held(*f.g, 9600, serial5, "m"), "destroyed: the hold holds it");
    f.game.items.erase(9600);
    for (int i = 0; i < 2; ++i) f.tick();
    check(!held(*f.g, 9600, serial5, "m"), "destroyed: the item is gone and Kiln.Saves keeps no record of it: its hold is dropped");
    Gate::set_away(nullptr);
}

// Kiln.Gate's GateKey.ItemRecord ("i:<record id>") names an item by its saved record: the binder cannot read that form, so the
// Gate asks the saves (gate_host.h set_record_keys) for the item that carries the record now, on the world's thread
bool record_key(std::string_view, std::string_view text, KilnGateKey* out, std::string* why) {
    if (text == "i:5f1c09aa31d2e0b4") return *out = item(9120, (2ull << 60) | 7), true;
    *why = "gate:no_key: no item carries the record " + std::string(text);
    return false;
}
void test_item_by_record() {
    Gate::set_record_keys(&record_key);
    Fixture f;
    f.g->set_mod_order(ks(R"([{"mod":"m","gate":1,"state":"loaded"}])"));
    const KilnOwner m = f.mod("m");
    KilnGateField fi{};
    fi.size = sizeof fi;
    KilnGateKey k{};
    check(f.g->resolve(ks("itemState[i:5f1c09aa31d2e0b4].durability"), &fi, &k) == KILN_OK && k.kind == KILN_GATE_KEY_ITEM && k.a == 9120 &&
              k.b == ((2ull << 60) | 7),
          "record: itemState[i:<record id>] resolves to the item that carries the record now");
    const uint64_t t = f.put(m, "itemState[i:5f1c09aa31d2e0b4].durability", vi(33));
    f.tick();
    f.tick();
    check(f.game.items[9120].durability == 33 && res(*f.g, t).outcome == KILN_GATE_APPLIED, "record: a write by the record's ref writes that item");
    fi = KilnGateField{};
    fi.size = sizeof fi;
    check(f.g->resolve(ks("itemState[i:0123456789abcdef].durability"), &fi, &k) == KILN_ERR_NOT_FOUND &&
              std::string(fi.reason).find("no item carries") != std::string::npos,
          "record: a record no item carries is refused, with the saves' reason");
    Gate::set_record_keys(nullptr);
}
}  // namespace

int main() {
    test_int3b_hold_above_max();
    test_keys();
    test_item_transaction();
    test_item_values();
    test_coalesced_durability_completion();
    test_cancelled_legacy_callbacks(false);
    test_cancelled_legacy_callbacks(true);
    test_old_api_and_revert();
    test_inventory();
    test_refused_equip_tickets();
    test_short_legacy_requests();
    test_front_callback_before_return();
    test_saved_with_the_world();
    test_leave_and_back();
    test_item_by_record();
    {
        Fixture f;
        const KilnOwner owner = f.mod("departing");
        KilnItemsRequest give{};
        give.size = sizeof give, give.entity = 1, give.item = 0x2222, give.count = 3;
        uint64_t ticket = 0;
        int calls = 0;
        auto done = [](const KilnItemsResult*, void* user) { ++*static_cast<int*>(user); };
        check(kiln::gate_items_front::give(false, owner, &give, done, &calls, &ticket, &kitems::submit_give) == KILN_OK,
              "give before retirement");
        kiln::retire::mark(owner);
        KilnItemsResult result{};
        result.size = sizeof result, result.ticket = ticket, result.entity = 1, result.status = KILN_ITEMS_DONE;
        result.done = result.requested = 3;
        kitems::deliver(kitems::give_callbacks, result);
        check(calls == 0 && has(f.records(), "\"action\":\"inventoryState.give\""),
              "retirement silences the caller but keeps the Gate receipt");
    }
    return finish("gate_items_test");
}
