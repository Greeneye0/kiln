// SPDX-License-Identifier: MIT
// kiln.gemcraft host test (gem wave G3): the forge actions' logic without game memory (gems_logic.h): request checks,
// equipment_actions' declaration against the handler's iterator layout, the hold book of players' actions, what a
// snapshot before and after says an action did, the prechecks, and a free or replaced cost around the game's action.
#include <cstdio>
#include <cstring>
#include <algorithm>
#include <map>
#include <string>
#include <vector>

#include "../gems_logic.h"

namespace {
int failures = 0;
void check(bool ok, const char* what) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", what);
    failures += !ok;
}

using namespace kitems::gems;

KilnGemRequest req(uint32_t action) {
    KilnGemRequest r{};
    r.size = sizeof r;
    r.action = action;
    r.player = 1;
    r.forge = 900;
    return r;
}

void requests() {
    KilnGemRequest r = req(KILN_GEM_ACTION_SLOT);
    r.carrier = 2001;
    r.gem_slot = KILN_SLOT_ID(2100, 3);
    check(request_valid(r), "request: Slot with a carrier and a gem slot");
    KilnGemRequest x = r;
    x.gem_slot = 0;
    check(!request_valid(x), "request: Slot without a gem slot is refused");
    x = r;
    x.carrier = 0;
    check(!request_valid(x), "request: Slot without a carrier is refused");
    x = r;
    x.player = 0;
    check(!request_valid(x), "request: player 0 is refused");
    x = r;
    x.reserved[1] = 1;
    check(!request_valid(x), "request: a reserved field is refused");
    x = r;
    x.gem_slot = KILN_SLOT_ID(2100, 8);
    check(!request_valid(x), "request: slot index 8 is refused");
    x = r;
    x.size = sizeof x - 4;
    check(!request_valid(x), "request: a short struct is refused");
    x = r;
    x.flags = KILN_GEM_FREE | KILN_GEM_COST;
    check(!request_valid(x), "request: FREE and COST together are refused");
    x = r;
    x.flags = 0x80;
    check(!request_valid(x), "request: an unknown flag is refused");
    x = r;
    x.cost_item = 5;
    check(!request_valid(x), "request: a cost item without KILN_GEM_COST is refused");
    x = r;
    x.flags = KILN_GEM_COST;
    x.cost_count = 3;
    check(!request_valid(x), "request: a cost count without an item is refused");
    x.cost_item = 0x1234;
    check(request_valid(x), "request: KILN_GEM_COST 3 x item");
    x.cost_count = kMaxCostCount + 1;
    check(!request_valid(x), "request: a cost over 100000 is refused");
    x.cost_item = 0;
    x.cost_count = 0;
    check(request_valid(x), "request: KILN_GEM_COST 0 x nothing (free with Kiln's own wording)");

    KilnGemRequest u = req(KILN_GEM_ACTION_UNSLOT);
    u.carrier = 2001;
    check(request_valid(u), "request: Unslot with a carrier");
    u.gem_slot = KILN_SLOT_ID(2100, 1);
    check(!request_valid(u), "request: Unslot with a gem slot is refused");

    KilnGemRequest g = req(KILN_GEM_ACTION_UPGRADE);
    g.carrier = 2001;
    check(request_valid(g), "request: Upgrade of a socketed gem (carrier)");
    g.carrier = 0;
    g.gem_slot = KILN_SLOT_ID(2100, 0);
    check(request_valid(g), "request: Upgrade of a loose gem (slot)");
    g.carrier = 2001;
    check(!request_valid(g), "request: Upgrade with both carrier and slot is refused");
    g.carrier = g.gem_slot = 0;
    check(!request_valid(g), "request: Upgrade with neither is refused");
    KilnGemRequest c = req(KILN_GEM_ACTION_RECYCLE);
    c.carrier = 2001;
    check(request_valid(c), "request: Recycle of a socketed gem");
    c.action = 5;
    check(!request_valid(c), "request: action 5 is refused");
    c.action = 0;
    check(!request_valid(c), "request: action 0 (Invalid) is refused");

    // review fix: KILN_GEM_RETURN, a forgeless free unsocket into the player's own inventory (Gems.ReturnSocketedGems)
    KilnGemRequest rt = req(KILN_GEM_ACTION_UNSLOT);
    rt.forge = 0;
    rt.carrier = 2001;
    rt.flags = KILN_GEM_RETURN;
    check(request_valid(rt), "request: RETURN: an Unslot of a carrier without a forge");
    rt.gem = 3001;
    check(request_valid(rt), "request: RETURN may name the gem it expects in the socket");
    KilnGemRequest bad = rt;
    bad.forge = 900;
    check(!request_valid(bad), "request: RETURN with a forge is refused (it never runs the forge's handler)");
    bad = rt;
    bad.holder = 1127;
    check(!request_valid(bad), "request: RETURN with a holder is refused (the player's own inventories only)");
    bad = rt;
    bad.flags = KILN_GEM_RETURN | KILN_GEM_FREE;
    check(!request_valid(bad), "request: RETURN with FREE is refused");
    bad = rt;
    bad.action = KILN_GEM_ACTION_UPGRADE;
    check(!request_valid(bad), "request: RETURN on an Upgrade is refused");
    bad = rt;
    bad.carrier = 0;
    check(!request_valid(bad), "request: RETURN without a carrier is refused");
}

std::vector<std::vector<std::string>> game_lists() {
    // equipment_actions as server 26430253 declares it (sigdb/programs/server/f0d824be...json), descriptor order
    std::vector<std::vector<std::string>> l(16);
    l[2] = {"PlayerInput"};
    l[4] = {"Equipment", "ServerConsumedPlayerInput"};
    l[6] = {"BalancingRegistry", "g38_items::ItemRegistry", "g38_items::RecipeRegistry", "impact::AttributeRegistry"};
    l[7] = {"KnowledgeTriggerQueue"};
    l[8] = {"ShroudForge"};
    l[10] = {"Inventory", "InventoryEmptyState", "InventorySetup", "ItemState", "Level", "OwnerRelationship", "SlotSelection",
             "WeaponGemSlot"};
    l[15] = {"GemCraftingEvent", "InventoryFull"};
    return l;
}

// equipment_actions as server 27054986 declares it (tools/typegen/catalog.py on d6037fd6...: CurrentTransform read and
// PlayerBasesSystemServer, a singleton read, are new), descriptor order
std::vector<std::vector<std::string>> game_lists_27054986() {
    auto l = game_lists();
    l[2] = {"CurrentTransform", "PlayerInput"};
    l[6] = {"BalancingRegistry", "PlayerBasesSystemServer", "g38_items::ItemRegistry", "g38_items::RecipeRegistry",
            "impact::AttributeRegistry"};
    return l;
}

// The engine's iterator layout (native/services/world/layout.h, what kiln.world's foreign views compute): [0] ctx, TPL,
// READ, WRITE (6 qwords each) by type index, singletons read then write in descriptor order, OTHER_TPL, OTHER_READ,
// OTHER_WRITE by type index, EVENTS_IN by type index, EVENTS_OUT in descriptor order. `index` gives a component's type
// index (names absent: by name). Returns the slot of every name (-1: not declared) and the iterator's bytes.
struct FakeEngine {
    std::map<std::string, int> index;
    std::map<std::pair<int, std::string>, int> slot;
    uint32_t bytes = 0;
    explicit FakeEngine(const std::vector<std::vector<std::string>>& l, std::map<std::string, int> idx = {}) : index(std::move(idx)) {
        int at = 1;
        auto group = [&](std::initializer_list<int> ids, int stride, bool sort) {
            std::vector<std::pair<int, std::string>> items;
            for (int id : ids)
                if (static_cast<size_t>(id) < l.size())
                    for (const std::string& n : l[static_cast<size_t>(id)]) items.push_back({id, n});
            if (sort)
                std::stable_sort(items.begin(), items.end(), [&](const auto& a, const auto& b) { return key(a.second) < key(b.second); });
            for (const auto& it : items) {
                slot[it] = at;
                at += stride;
            }
        };
        group({0, 1}, 1, true);
        group({2, 3}, 1, true);
        group({4, 5}, 6, true);
        group({6, 7}, 1, false);
        group({8}, 1, true);
        group({9}, 1, true);
        group({10}, 1, true);
        group({14}, 1, true);
        group({15}, 1, false);
        bytes = static_cast<uint32_t>(at) * 8;
    }
    std::string key(const std::string& n) const {
        auto i = index.find(n);
        char b[16];
        std::snprintf(b, sizeof b, "%08d", i == index.end() ? 99999999 : i->second);
        return i == index.end() ? std::string("~") + n : std::string(b);
    }
    int operator()(int list, const std::string& name) const {
        auto i = slot.find({list, name});
        return i == slot.end() ? -1 : i->second;
    }
};

void layout() {
    char why[160] = "";
    // server 26430253 / client 26430625 (docs/re/gems-forge.md): the layout the handler was measured with
    const Layout m = layout_26430253();
    check(m.qwords == 30 && m.bytes() == 0xf0, "layout 26430253: the handler's iterator is 30 qwords (0xf0, sigdb gems/iter.size)");
    check(m.slot[R_INPUT] == 1 && m.slot[R_EQUIPMENT] == 2 && m.slot[R_CONSUMED] == 0x40 / 8 && m.slot[R_BALANCING] == 0x70 / 8 &&
              m.slot[R_ITEMS] == 0x78 / 8 && m.slot[R_RECIPES] == 0x80 / 8 && m.slot[R_ATTRIBUTES] == 0x88 / 8 &&
              m.slot[R_KNOWLEDGE] == 0x90 / 8 && m.slot[R_FORGE_TPL] == 0x98 / 8 && m.slot[R_INVENTORY] == 0xa0 / 8 &&
              m.slot[R_SETUP] == 0xb0 / 8 && m.slot[R_LEVEL] == 0xc0 / 8 && m.slot[R_GEMSLOT] == 0xd8 / 8 &&
              m.slot[R_EV_GEM] == 0xe0 / 8 && m.slot[R_EV_FULL] == 0xe8 / 8 && m.slot[R_TRANSFORM] == -1 && m.slot[R_BASES] == -1,
          "layout 26430253: the slots the handler reads (+0x08 input, +0x40 consumed, +0x70 balancing, +0x98 forge, +0xa0 "
          "Inventory, +0xc0 Level, +0xd8 WeaponGemSlot, +0xe0 GemCraftingEvent)");
    auto l = game_lists();
    check(lists_match(l, why, sizeof why), "layout: equipment_actions' declaration on 26430253 matches the measured layout");
    auto q = l;
    for (auto& s : q[10]) s = "keen::ecs::" + s;
    check(lists_match(q, why, sizeof why), "layout: names with keen::ecs:: are the same names");
    q = l;
    std::swap(q[10][0], q[10][7]);
    check(lists_match(q, why, sizeof why), "layout: other-write order does not matter (iterator order is by type index)");
    q = l;
    std::swap(q[6][1], q[6][2]);
    check(!lists_match(q, why, sizeof why), "layout: singleton order matters to the measured layout (descriptor order)");
    q = l;
    std::swap(q[15][0], q[15][1]);
    check(!lists_match(q, why, sizeof why), "layout: event sender order matters to the measured layout (descriptor order)");
    FakeEngine reordered_events(q);
    Layout event_layout;
    check(make_layout(q, reordered_events.bytes, reordered_events, &event_layout, why, sizeof why) &&
              event_layout.slot[R_EV_GEM] == m.slot[R_EV_FULL] && event_layout.slot[R_EV_FULL] == m.slot[R_EV_GEM],
          "layout: reordered event senders are mapped by name instead of using the old table");
    q = l;
    q[10].push_back("Fuel");
    check(!lists_match(q, why, sizeof why) && std::strstr(why, "list 10"), "layout: one more other-write accessor is not the measured layout");
    q = game_lists_27054986();
    check(!lists_match(q, why, sizeof why), "layout: 27054986's declaration is not the measured 26430253 one");

    // the layout from the declaration and the engine's slots (kiln.world's foreign view), per build
    Layout a;
    FakeEngine e26(l);
    check(e26.bytes == 0xf0, "engine 26430253: 0xf0 bytes (what equipment_actions' update steps its iterator by)");
    check(make_layout(l, e26.bytes, e26, &a, why, sizeof why) && std::memcmp(a.slot, m.slot, sizeof a.slot) == 0 && a.qwords == 30,
          "layout 26430253 from the declaration: exactly the measured layout");
    const auto n = game_lists_27054986();
    FakeEngine e27(n, {{"CurrentTransform", 10}, {"PlayerInput", 20}, {"Equipment", 30}, {"ServerConsumedPlayerInput", 40}});
    Layout b;
    const bool built = make_layout(n, e27.bytes, e27, &b, why, sizeof why);
    std::printf("     (27054986: %s)\n", built ? "built" : why);
    // server 27054986 (0x1474a0): rbx = [rcx+0x10] PlayerInput, [r12+0x48] consumed, [r12+0x08] CurrentTransform (the
    // setup's position), [r12+0x18] Equipment, [r12+0x78] Balancing, [r12+0x80] PlayerBasesSystemServer (setup +0xd8),
    // [r12+0x88] ItemRegistry, [r12+0x90] RecipeRegistry, [r12+0x98] AttributeRegistry, [r12+0xa0] KnowledgeTriggerQueue,
    // [r12+0xa8] ShroudForge, [r12+0xb0..0xe8] the eight other writes, [r12+0xf0] GemCraftingEvent, [r12+0xf8] InventoryFull
    check(built && b.qwords == 32 && b.bytes() == 0x100 && b.slot[R_TRANSFORM] == 1 && b.slot[R_INPUT] == 2 && b.slot[R_EQUIPMENT] == 3 &&
              b.slot[R_CONSUMED] == 0x48 / 8 && b.slot[R_BALANCING] == 0x78 / 8 && b.slot[R_BASES] == 0x80 / 8 &&
              b.slot[R_ITEMS] == 0x88 / 8 && b.slot[R_RECIPES] == 0x90 / 8 && b.slot[R_ATTRIBUTES] == 0x98 / 8 &&
              b.slot[R_KNOWLEDGE] == 0xa0 / 8 && b.slot[R_FORGE_TPL] == 0xa8 / 8 && b.slot[R_INVENTORY] == 0xb0 / 8 &&
              b.slot[R_EMPTY] == 0xb8 / 8 && b.slot[R_SETUP] == 0xc0 / 8 && b.slot[R_ITEMSTATE] == 0xc8 / 8 &&
              b.slot[R_LEVEL] == 0xd0 / 8 && b.slot[R_OWNER] == 0xd8 / 8 && b.slot[R_SLOTSEL] == 0xe0 / 8 &&
              b.slot[R_GEMSLOT] == 0xe8 / 8 && b.slot[R_EV_GEM] == 0xf0 / 8 && b.slot[R_EV_FULL] == 0xf8 / 8,
          "layout 27054986 from the declaration: 0x100 bytes, the slots the handler's code reads (+0x10 input, +0x48 consumed, "
          "+0xa8 forge, +0xd0 Level, +0xe8 WeaponGemSlot, +0xf0 GemCraftingEvent)");
    q = n;
    for (auto& s : q[2]) s = "keen::ecs::" + s;
    FakeEngine eq(q, {{"keen::ecs::CurrentTransform", 10}, {"keen::ecs::PlayerInput", 20}, {"Equipment", 30}, {"ServerConsumedPlayerInput", 40}});
    Layout c;
    check(make_layout(q, eq.bytes, eq, &c, why, sizeof why) && c.slot[R_INPUT] == 2 && c.slot[R_TRANSFORM] == 1,
          "layout: qualified names (keen::ecs::) are the same names, looked up as stored");
    q = n;
    q[10].push_back("Fuel");
    FakeEngine ef(q);
    check(!make_layout(q, ef.bytes, ef, &c, why, sizeof why) && std::strstr(why, "Fuel"),
          "layout: a name Kiln does not hand the handler (one more other-write accessor) is refused, named");
    q = n;
    q[15].pop_back();
    FakeEngine ee(q);
    check(!make_layout(q, ee.bytes, ee, &c, why, sizeof why) && std::strstr(why, "InventoryFull"), "layout: a missing event sender is refused, named");
    q = n;
    q[3] = {"Actor"};
    FakeEngine eo(q);
    check(!make_layout(q, eo.bytes, eo, &c, why, sizeof why), "layout: an optional read Kiln does not know is refused");
    q = n;
    q[2] = {"PlayerInput"};
    FakeEngine et(q);
    check(make_layout(q, et.bytes, et, &c, why, sizeof why) && c.slot[R_TRANSFORM] == -1 && c.slot[R_INPUT] == 1 && c.qwords == 31,
          "layout: CurrentTransform and PlayerBasesSystemServer are optional (26430253 has neither)");
    check(!make_layout(n, e27.bytes + 8, e27, &c, why, sizeof why), "layout: an iterator bigger than the names fill is refused (a qword Kiln would not fill)");
    check(!make_layout(n, e27.bytes - 8, e27, &c, why, sizeof why), "layout: an iterator smaller than the names need is refused");
    auto overlap = [&](int list, const std::string& name) { return name == "InventoryFull" ? e27(15, "GemCraftingEvent") : e27(list, name); };
    check(!make_layout(n, e27.bytes, overlap, &c, why, sizeof why), "layout: two names on one qword are refused");
    auto none = [&](int list, const std::string& name) { return name == "ShroudForge" ? -1 : e27(list, name); };
    check(!make_layout(n, e27.bytes, none, &c, why, sizeof why), "layout: a name the engine's view has no slot for is refused");
    check(!make_layout(n, kMaxIterQwords * 8 + 8, e27, &c, why, sizeof why), "layout: an iterator over Kiln's buffer is refused");
}

KilnGemCraft info(uint32_t player, uint32_t version) {
    KilnGemCraft c{};
    c.size = sizeof c;
    c.player = player;
    c.version = version;
    c.action = KILN_GEM_ACTION_UPGRADE;
    return c;
}

void hold_book() {
    HoldBook b;
    using Now = HoldBook::Now;
    KilnGemCraft i = info(1, 7);
    check(b.on_action(1, 7, 100, &i) == Now::Hold, "hold: a new action is held");
    check(b.on_action(1, 7, 101, &i) == Now::Hold, "hold: still held without an answer");
    uint32_t n = 0;
    std::vector<KilnGemCraft> got;
    b.report([&](const Held& h) { got.push_back(h.info); }, 8);
    check(got.size() == 1 && got[0].version == 7 && got[0].player == 1, "hold: reported once with its record");
    got.clear();
    b.report([&](const Held& h) { got.push_back(h.info); }, 8);
    check(got.empty(), "hold: not reported twice");
    check(!b.decide(1, 8, true), "hold: an answer for another version is not taken");
    check(b.decide(1, 7, false), "hold: allow");
    check(b.on_action(1, 7, 102, &i) == Now::Run, "hold: allowed: it runs");
    check(b.size() == 0, "hold: the entry goes once it ran");

    check(b.on_action(2, 3, 200, nullptr) == Now::Hold && b.decide(2, 3, true), "hold: a second player's action, canceled");
    check(b.on_action(2, 3, 201, nullptr) == Now::Cancel, "hold: canceled: the hook consumes it without a forge");
    check(b.canceled() == 1, "hold: the cancel is counted");

    check(b.on_action(3, 1, 300, nullptr) == Now::Hold, "hold: held at step 300");
    check(b.on_action(3, 1, 300 + kHoldTimeoutSteps - 1, nullptr) == Now::Hold, "hold: still held one step before the timeout");
    check(b.on_action(3, 1, 300 + kHoldTimeoutSteps, nullptr) == Now::Run && b.timed_out() == 1, "hold: nobody answered in 8 steps: it runs");

    check(b.on_action(4, 1, 400, nullptr) == Now::Hold, "hold: player 4 v1 held");
    check(b.on_action(4, 2, 401, nullptr) == Now::Hold && b.size() == 1, "hold: a newer version replaces the older one");
    check(!b.decide(4, 1, false) && b.decide(4, 2, false), "hold: the old version cannot be answered, the new one can");

    HoldBook r;
    r.on_action(5, 1, 10, nullptr);
    r.release_all();
    check(r.on_action(5, 1, 11, nullptr) == Now::Run, "hold: holding stopped: what was held runs");
    r.on_action(6, 1, 10, nullptr);
    r.decide(6, 1, true);
    r.release_all();
    check(r.on_action(6, 1, 11, nullptr) == Now::Cancel, "hold: a cancel stands when holding stops");
    r.on_action(7, 1, 10, nullptr);
    r.expire(500, 250);
    check(r.size() == 0, "hold: an entry the hook never asked about again is dropped (the player left)");
    (void)n;

    // review fixes
    HoldBook q;
    q.on_action(8, 1, 10, nullptr);
    q.release_all();
    got.clear();
    q.report([&](const Held& h) { got.push_back(h.info); }, 8);
    check(got.empty(), "hold: an action released before Pre saw it is not reported (a cancel could no longer stop it)");
    check(q.on_action(8, 1, 11, nullptr) == Now::Run, "hold: ... and it runs");

    HoldBook nh;  // holding stopped: the hook asks the book without holding anything new
    check(nh.on_action(9, 1, 10, nullptr, false) == Now::Run && nh.size() == 0 && nh.total() == 0,
          "hold: not holding: a new action runs at once, nothing is recorded or reported");
    nh.on_action(9, 2, 11, nullptr);
    nh.decide(9, 2, true);
    check(nh.on_action(9, 2, 12, nullptr, false) == Now::Cancel, "hold: not holding any more: a cancel already given still stands");
    nh.on_action(9, 3, 13, nullptr);
    check(nh.on_action(9, 4, 14, nullptr, false) == Now::Run && nh.size() == 0,
          "hold: not holding: a newer version drops the older entry and runs");

    HoldBook lp;  // the game's handler did not consume a version it ran (no Level on the gem): it comes back every step
    lp.on_action(10, 5, 20, nullptr);
    lp.decide(10, 5, false);
    check(lp.on_action(10, 5, 21, nullptr) == Now::Run, "hold: allowed version 5 runs");
    check(lp.on_action(10, 5, 22, nullptr) == Now::Run && lp.size() == 0 && lp.total() == 1,
          "hold: the same version again (the handler left it unconsumed): it runs again, never held or reported twice");
    got.clear();
    lp.report([&](const Held& h) { got.push_back(h.info); }, 8);
    check(got.empty(), "hold: no second GemCraftingEvent for a version that already ran");
    check(lp.on_action(10, 6, 23, nullptr) == Now::Hold && lp.total() == 2, "hold: the player's next version is held as usual");
    HoldBook to;
    to.on_action(11, 1, 30, nullptr);
    check(to.on_action(11, 1, 30 + kHoldTimeoutSteps, nullptr) == Now::Run, "hold: timed out: runs");
    check(to.on_action(11, 1, 30 + kHoldTimeoutSteps + 1, nullptr) == Now::Run && to.size() == 0,
          "hold: a timed-out version seen again runs without a new hold");
    to.expire(30 + kHoldTimeoutSteps + 1 + 251, 250);
    check(to.on_action(11, 1, 600, nullptr) == Now::Hold, "hold: the memory of a version that ran expires with the book's entries");
}

void gifts() {
    check(gift_left(0, 40, 40) == 0, "gift: nothing given, nothing to take back");
    check(gift_left(27, 57, 30) == 0, "gift: the game took its price (57 -> 30): nothing to take back");
    check(gift_left(27, 57, 57) == 27, "gift: the game took nothing (refused): all 27 back");
    check(gift_left(27, 57, 57 + 5) == 27, "gift: never more than was given");
    check(gift_left(27, 27, 0) == 0, "gift: the player had none of their own: the game took exactly the gift");
    check(gift_left(27, 20, 20) == 20, "gift: a count lower than the gift (something else took some) takes back what is there");
}

void setup_block() {
    for (int build = 0; build < 2; ++build) {
        Layout L = layout_26430253();
        if (build == 1) {
            const auto n = game_lists_27054986();
            FakeEngine e27(n, {{"CurrentTransform", 10}, {"PlayerInput", 20}, {"Equipment", 30}, {"ServerConsumedPlayerInput", 40}});
            char why[160] = "";
            check(make_layout(n, e27.bytes, e27, &L, why, sizeof why), "setup 27054986: layout");
        }
        const char* b = build ? " (27054986)" : " (26430253)";
        uint64_t h[kMaxIterQwords];
        for (uint32_t i = 0; i < kMaxIterQwords; ++i) h[i] = 0x1000u + i;
        alignas(16) uint8_t s[0xF0];
        std::memset(s, 0xCC, sizeof s);
        handler_setup(L, h, 2542, 0xC8, s);
        auto q = [&](int off) {
            uint64_t v;
            std::memcpy(&v, s + off, 8);
            return v;
        };
        auto at = [&](Role r) { return h[L.slot[r]]; };
        uint32_t op = 0;
        std::memcpy(&op, s + 0xC8, 4);
        std::string w;
        // server 0x144c1c..0x144d03 / client 0x3858ec..0x3859d3: the block the gem handler hands InventoryTxInit (27054986's
        // own block also sets stock mode 2, PlayerBasesSystemServer and the player's position, for its base-storage payment;
        // the forgeless return pays nothing, so it keeps stock mode 0)
        w = std::string("setup: flags 4 (InventoryFull to the operator), stock mode 0") + b;
        check(s[0] == 4 && s[1] == 0, w.c_str());
        w = std::string("setup: ctx, ItemRegistry, BalancingRegistry; no AttributeRegistry (as the handler)") + b;
        check(q(0x08) == h[0] && q(0x10) == at(R_ITEMS) && q(0x18) == at(R_BALANCING) && q(0x20) == 0, w.c_str());
        w = std::string("setup: the seven inventory accessors at the handler's offsets") + b;
        check(q(0x28) == at(R_SETUP) && q(0x30) == at(R_INVENTORY) && q(0x38) == at(R_SLOTSEL) && q(0x40) == at(R_ITEMSTATE) &&
                  q(0x48) == at(R_OWNER) && q(0x50) == at(R_SETUP) && q(0x58) == at(R_EMPTY), w.c_str());
        w = std::string("setup: WeaponGemSlot at +0x60: a socket {carrier, 0} is a slot of the transaction") + b;
        check(q(0x60) == at(R_GEMSLOT), w.c_str());
        w = std::string("setup: no NetworkFuel, no Fuel, no PickupEvent, the InventoryFull sender, no knowledge queue") + b;
        check(q(0x68) == 0 && q(0x70) == 0 && q(0xA0) == 0 && q(0xA8) == at(R_EV_FULL) && q(0xC0) == 0, w.c_str());
        w = std::string("setup: the player as the operator, the rest zero (no bases, no position)") + b;
        check(op == 2542 && q(0xD0) == 0 && q(0xD8) == 0 && q(0xE0) == 0 && q(0xE8) == 0, w.c_str());
    }
}

// The handler's payment, per build: server 26430253 / client 26430625 call gems/PayMaterial in each branch; server
// 27054986 calls one helper (0x149360) that pays a one-line list through rules/InventoryPay (0x1493ec).
void payment_sites() {
    uint8_t code[16] = {};
    auto call = [&](uintptr_t at, uintptr_t to) {
        code[0] = 0xE8;
        const int32_t rel = static_cast<int32_t>(static_cast<int64_t>(to) - static_cast<int64_t>(at + 5));
        std::memcpy(code + 1, &rel, 4);
    };
    call(0x14544b, 0x1b0d60);
    check(pay_kind(code, 0x14544b, 0x1b0d60, 0x199c80) == PayKind::Material, "pay site: 26430253's Slot payment calls gems/PayMaterial");
    call(0x1493ec, 0x19d000);
    check(pay_kind(code, 0x1493ec, 0x1b3fa0, 0x19d000) == PayKind::Lines, "pay site: 27054986's helper calls rules/InventoryPay");
    check(pay_kind(code, 0x1493ec, 0x1b3fa0, 0) == PayKind::None, "pay site: InventoryPay not resolved: no kind");
    call(0x1493ec, 0x123456);
    check(pay_kind(code, 0x1493ec, 0x1b3fa0, 0x19d000) == PayKind::None, "pay site: a call elsewhere (another detour) is no pay site");
    code[0] = 0xE9;
    check(pay_kind(code, 0x1493ec, 0x1b3fa0, 0x19d000) == PayKind::None, "pay site: not a call");
    check(pay_kind(nullptr, 0x1493ec, 0x1b3fa0, 0x19d000) == PayKind::None, "pay site: no bytes");

    // the helper's one cost line at the InventoryPay call: rdx = {lines, count}, r9 = 1 (multiplier), [rsp+0x20] = 0
    alignas(8) uint8_t line[kLineBytes] = {};
    const uint32_t item = 0x2f00a1, count = 27;
    std::memcpy(line + kLineItem, &item, 4);
    std::memcpy(line + kLineCount, &count, 4);
    uint64_t span[2] = {reinterpret_cast<uint64_t>(line), 1};
    PayLine pl;
    check(pay_line(span, 1, 0, &pl) && pl.item == item && pl.count == count && pl.line == line,
          "pay line: the helper's one line (item +0x10, count +0x14)");
    check(!pay_line(span, 2, 0, &pl), "pay line: another multiplier is not the helper's call");
    check(!pay_line(span, 1, 0x55, &pl), "pay line: an item override is not the helper's call");
    span[1] = 2;
    check(!pay_line(span, 1, 0, &pl), "pay line: two lines are not the helper's call");
    span[1] = 1;
    span[0] = 0;
    check(!pay_line(span, 1, 0, &pl), "pay line: no lines");
    check(!pay_line(nullptr, 1, 0, &pl), "pay line: no span");
    span[0] = reinterpret_cast<uint64_t>(line);
    check(pay_line(span, 1, 0, &pl), "pay line: read again");
    set_line_count(pl, 31);
    uint32_t now = 0;
    std::memcpy(&now, line + kLineCount, 4);
    check(now == 31 && pay_line(span, 1, 0, &pl) && pl.count == 31, "pay line: the count Kiln leaves the game's call");
}

// What Kiln counts and reports for the game's own payment where the handler also pays from the base's Magic chests (27054986:
// the transaction's stock mode 2, behind CanAccessInventories): the player's own count no longer decides.
void base_payment() {
    check(own_payment_have(false, 12) == 12, "own payment: where the game takes from the player alone, the player's count decides");
    check(own_payment_have(true, 12) == UINT32_MAX, "own payment: where the game also takes from the base, Kiln lets the game decide");
    check(own_paid(false, true, 5, 27) == 5, "paid: measured in the player's inventories where the game pays from them alone");
    check(own_paid(true, true, 5, 27) == 27, "paid: the game's price where it also pays from the base (one transaction, done = paid)");
    check(own_paid(true, false, 5, 27) == 0, "paid: nothing for an action the game refused");
    check(refused_status(true, 3, 27) == KILN_GEM_NOT_ENOUGH, "refused: short in the player's bag where the base pays too: not enough");
    check(refused_status(true, 30, 27) == KILN_GEM_REFUSED, "refused: the player had enough: another of the game's checks");
    check(refused_status(false, 3, 27) == KILN_GEM_REFUSED, "refused: where only the player pays, Kiln's precheck said not enough first");
}

void judging() {
    Snapshot b, a;
    b.socket = a.socket = true;
    b.source_item = 0x55;
    b.source_count = 1;
    b.source_pide = 3001;
    b.gem_pide = 3001;
    b.material = 40;
    a.socket_item = 0x55;
    a.socket_pide = 3001;
    a.material = 35;
    Outcome o = judge(KILN_GEM_ACTION_SLOT, b, a);
    check(o.status == KILN_GEM_DONE && o.paid == 5, "judge: Slot: the socket holds the gem from the slot; 5 paid");
    a.socket_pide = 0;
    a.socket_item = 0;
    check(judge(KILN_GEM_ACTION_SLOT, b, a).status == KILN_GEM_REFUSED, "judge: Slot: the socket is still empty: refused");

    Snapshot ub, ua;
    ub.socket = ua.socket = true;
    ub.socket_pide = 3001;
    ub.socket_item = 0x55;
    ub.gem_pide = 3001;
    ua.gem_in_player = true;
    check(judge(KILN_GEM_ACTION_UNSLOT, ub, ua).status == KILN_GEM_DONE, "judge: Unslot: socket empty, the gem in the backpack");
    ua.gem_in_player = false;
    check(judge(KILN_GEM_ACTION_UNSLOT, ub, ua).status == KILN_GEM_REFUSED, "judge: Unslot: the gem is gone (not in the backpack): refused");

    Snapshot gb, ga;
    gb.gem_pide = ga.gem_pide = 3001;
    gb.level_known = ga.level_known = true;
    gb.level = 9;
    ga.level = 10;
    gb.material = 30;
    ga.material = 3;
    o = judge(KILN_GEM_ACTION_UPGRADE, gb, ga);
    check(o.status == KILN_GEM_DONE && o.level_after == 10 && o.paid == 27, "judge: Upgrade: level 9 -> 10, 27 paid");
    ga.level = 9;
    check(judge(KILN_GEM_ACTION_UPGRADE, gb, ga).status == KILN_GEM_REFUSED, "judge: Upgrade: level unchanged: refused");

    Snapshot rb, ra;
    rb.gem_pide = 3001;
    rb.level = 12;
    rb.essence = 4;
    ra.essence = 13;
    o = judge(KILN_GEM_ACTION_RECYCLE, rb, ra);
    check(o.status == KILN_GEM_DONE && o.got == 9 && o.level_after == 0, "judge: Recycle: the gem is gone, 9 essence got");
    ra.gem_pide = 3001;
    check(judge(KILN_GEM_ACTION_RECYCLE, rb, ra).status == KILN_GEM_REFUSED, "judge: Recycle: the gem is still there: refused");
}

void prechecks() {
    const char* why = "";
    Snapshot s;
    s.socket = true;
    s.source_pide = 3001;
    s.gem_pide = 3001;
    s.gem_category = kWeaponGemCategory;
    check(precheck(KILN_GEM_ACTION_SLOT, s, 10, 5, 5, true, &why) == KILN_GEM_DONE, "precheck: Slot ok (5 to pay, 5 there)");
    check(precheck(KILN_GEM_ACTION_SLOT, s, 10, 5, 4, true, &why) == KILN_GEM_NOT_ENOUGH, "precheck: Slot: cannot pay");
    check(precheck(KILN_GEM_ACTION_SLOT, s, 0, 0, 0, true, &why) == KILN_GEM_NO_FORGE, "precheck: no forge (maxGemLevel 0)");
    s.socket_pide = 3002;
    check(precheck(KILN_GEM_ACTION_SLOT, s, 10, 0, 0, true, &why) == KILN_GEM_OCCUPIED, "precheck: Slot: socket holds a gem");
    s.socket = false;
    check(precheck(KILN_GEM_ACTION_SLOT, s, 10, 0, 0, true, &why) == KILN_GEM_NOT_FOUND, "precheck: Slot: no socket");
    Snapshot u;
    u.socket = true;
    check(precheck(KILN_GEM_ACTION_UNSLOT, u, 10, 0, 0, true, &why) == KILN_GEM_OCCUPIED, "precheck: Unslot: socket empty");
    u.socket_pide = 3001;
    check(precheck(KILN_GEM_ACTION_UNSLOT, u, 10, 0, 0, false, &why) == KILN_GEM_NO_ROOM, "precheck: Unslot: no backpack room");
    check(precheck(KILN_GEM_ACTION_UNSLOT, u, 10, 0, 0, true, &why) == KILN_GEM_DONE, "precheck: Unslot ok");
    Snapshot g;
    g.gem_pide = 3001;
    g.gem_category = kWeaponGemCategory;
    g.level_known = true;
    g.level = 10;
    g.cap = 105;
    check(precheck(KILN_GEM_ACTION_UPGRADE, g, 10, 0, 0, true, &why) == KILN_GEM_MAX_LEVEL, "precheck: Upgrade at the forge's maximum (10)");
    check(precheck(KILN_GEM_ACTION_UPGRADE, g, 15, 30, 30, true, &why) == KILN_GEM_DONE, "precheck: Upgrade below the forge's maximum");
    g.cap = 10;
    check(precheck(KILN_GEM_ACTION_UPGRADE, g, 50, 0, 0, true, &why) == KILN_GEM_MAX_LEVEL, "precheck: Upgrade at the gem's own cap");
    Snapshot r;
    check(precheck(KILN_GEM_ACTION_RECYCLE, r, 10, 0, 0, true, &why) == KILN_GEM_NOT_FOUND, "precheck: Recycle without a gem");

    // review fix: the handler takes any item with an entity as "the gem" (Recycle destroys it, Upgrade raises its Level);
    // Kiln refuses anything that is not a WeaponGem, and an item whose category it cannot read
    Snapshot sword;
    sword.socket = true;
    sword.source_pide = sword.gem_pide = 4001;
    sword.gem_category = 2;  // Weapons
    sword.level_known = true;
    sword.level = 3;
    sword.cap = 105;
    check(precheck(KILN_GEM_ACTION_RECYCLE, sword, 10, 0, 0, true, &why) == KILN_GEM_NOT_FOUND && std::strstr(why, "not a gem"),
          "precheck: Recycle of a sword (a loose slot naming a non-gem) is refused");
    check(precheck(KILN_GEM_ACTION_UPGRADE, sword, 10, 0, 0, true, &why) == KILN_GEM_NOT_FOUND,
          "precheck: Upgrade of a sword's Level through the forge is refused");
    check(precheck(KILN_GEM_ACTION_SLOT, sword, 10, 0, 0, true, &why) == KILN_GEM_NOT_FOUND, "precheck: Slot of a sword is refused");
    sword.gem_category = 0xFF;
    check(precheck(KILN_GEM_ACTION_RECYCLE, sword, 10, 0, 0, true, &why) == KILN_GEM_NOT_FOUND,
          "precheck: an item whose category cannot be read is refused (fail closed)");
    Snapshot odd;  // an odd socket content still comes out: Unslot only moves it into the backpack
    odd.socket = true;
    odd.socket_pide = odd.gem_pide = 4002;
    odd.gem_category = 2;
    check(precheck(KILN_GEM_ACTION_UNSLOT, odd, 10, 0, 0, true, &why) == KILN_GEM_DONE, "precheck: Unslot does not ask what the socket holds");

    // review fix: the forgeless return (KILN_GEM_RETURN)
    Snapshot ret;
    check(precheck_return(ret, true, &why) == KILN_GEM_NOT_FOUND, "return: no socket");
    ret.socket = true;
    check(precheck_return(ret, true, &why) == KILN_GEM_OCCUPIED, "return: an empty socket");
    ret.socket_pide = ret.gem_pide = 3001;
    check(precheck_return(ret, false, &why) == KILN_GEM_NO_ROOM, "return: no free backpack slot");
    check(precheck_return(ret, true, &why) == KILN_GEM_DONE, "return: ok (no forge, no cost)");
}

void costs() {
    KilnGemRequest r = req(KILN_GEM_ACTION_UPGRADE);
    r.carrier = 1;
    CostPlan p = plan_cost(r, 27);
    check(p.give_material == 0 && p.take_count == 0 && !p.replace_yield, "cost: the game's cost: nothing around the action");
    r.flags = KILN_GEM_FREE;
    p = plan_cost(r, 27);
    check(p.give_material == 27 && p.take_count == 0, "cost: free: the game's 27 given before (the game takes them back)");
    r.flags = KILN_GEM_COST;
    r.cost_item = 0x77;
    r.cost_count = 3;
    p = plan_cost(r, 27);
    check(p.give_material == 27 && p.take_item == 0x77 && p.take_count == 3, "cost: replaced: 27 given, 3 x 0x77 taken");
    p = plan_cost(r, 0);
    check(p.give_material == 0 && p.take_count == 3, "cost: replaced where the game charges nothing (Unslot): only the take");
    KilnGemRequest c = req(KILN_GEM_ACTION_RECYCLE);
    c.carrier = 1;
    c.flags = KILN_GEM_FREE;
    p = plan_cost(c, 9);
    check(p.replace_yield && p.yield_count == 0 && p.give_material == 0, "cost: Recycle free: the yield goes, nothing instead");
    c.flags = KILN_GEM_COST;
    c.cost_item = 0x99;
    c.cost_count = 2;
    p = plan_cost(c, 9);
    check(p.replace_yield && p.yield_item == 0x99 && p.yield_count == 2, "cost: Recycle replaced: 2 x 0x99 instead of the essence");
}
}  // namespace

// Owner's real-client check (2026-11-16, a client hosting its world): Gems.ReturnSocketedGems answered "no free backpack
// slot for the gem" twice with free backpack slots. The player's InventorySetup: links 0-1 Equipment (2), 2-6 Generic
// (4) pages all full, 7 a Virtual (5) link to the worn backpack's own InventorySetup with four Generic pages (1, 3, 8, 8
// free), 8 Currency (3). The precheck read only top-level Generic links; the game's unslot fills the backpack's pages too
// (as Items.Read lists them: engine.cpp walk).
void backpack_room() {
    struct Fake {
        std::map<uint32_t, std::vector<uint8_t>> setups, inventories;
        std::vector<uint8_t>& setup(uint32_t e, std::initializer_list<std::pair<uint32_t, uint8_t>> links) {
            auto& b = setups[e];
            b.assign(84, 0);
            int k = 0;
            for (auto [id, cat] : links) {
                std::memcpy(b.data() + 4 * k, &id, 4);
                b[0x40 + k] = cat;
                ++k;
            }
            return b;
        }
        void page(uint32_t e, int free) {
            auto& b = inventories[e];
            b.assign(96, 0);
            for (int j = 0; j < 8 - free; ++j) {
                const uint32_t item = 0x6a40e93a, count = 7;
                std::memcpy(b.data() + 12 * j, &item, 4);
                std::memcpy(b.data() + 12 * j + 4, &count, 4);
            }
        }
        bool room(uint32_t player) {
            return generic_room(
                setups.at(player).data(),
                [&](uint32_t e) -> const uint8_t* { auto it = setups.find(e); return it == setups.end() ? nullptr : it->second.data(); },
                [&](uint32_t e) -> const uint8_t* { auto it = inventories.find(e); return it == inventories.end() ? nullptr : it->second.data(); });
        }
    };
    Fake f;
    f.setup(1, {{2, 2}, {6577, 2}, {6590, 4}, {6591, 4}, {6592, 4}, {6593, 4}, {6594, 4}, {9000, 5}, {6600, 3}});
    f.page(2, 0), f.page(6577, 7), f.page(6600, 8);  // equipment and currency: never where a gem goes
    for (uint32_t e = 6590; e <= 6594; ++e) f.page(e, 0);
    f.setup(9000, {{6576, 4}, {6597, 4}, {6598, 4}, {6599, 4}});  // the worn backpack's own setup: its pages
    f.page(6576, 1), f.page(6597, 3), f.page(6598, 8), f.page(6599, 8);
    check(f.room(1), "room: free slots on the pages of a backpack behind a Virtual link count (the owner's player)");
    f.page(6576, 0), f.page(6597, 0), f.page(6598, 0), f.page(6599, 0);
    check(!f.room(1), "room: a full backpack and full Generic links: no room");
    f.page(6599, 1);
    check(f.room(1), "room: one free slot on the backpack's last page is room");
    f.page(6599, 0), f.page(6577, 8), f.page(6600, 8);
    check(!f.room(1), "room: free Equipment and Currency slots are not room for a gem");
    f.page(6592, 1);
    check(f.room(1), "room: a free slot on a top-level Generic link is room (as before)");
    f.page(6592, 0);
    f.setups.erase(9000);
    check(!f.room(1), "room: a Virtual link whose setup cannot be read gives no room of its own");
    f.setup(9000, {{9001, 5}});  // nested Virtual links, as the walk follows them (depth 3)
    f.setup(9001, {{9002, 5}});
    f.setup(9002, {{6599, 4}});
    f.page(6599, 2);
    check(f.room(1), "room: a page behind nested Virtual links counts");
    f.setup(9002, {{9000, 5}});  // a cycle ends at the depth limit
    check(!f.room(1), "room: a cycle of Virtual links ends (no room, no endless walk)");
}

// ---- 0.2.0-dev.29.15 (GitHub issue 61): separate holders, payers, the return, gem sources ----
void holders_and_payers() {
    // an older caller's 56-byte request: the appended fields read 0, nothing past its size is read
    struct Old {
        KilnGemRequest r;
        uint8_t poison[32];
    } old{};
    old.r = req(KILN_GEM_ACTION_SLOT);
    old.r.size = KILN_GEM_REQUEST_V1_SIZE;
    old.r.carrier = 2001;
    old.r.gem_slot = KILN_SLOT_ID(2100, 3);
    old.r.gem_holder = 777;  // inside the struct but past the caller's size: must not be read
    old.r.pay_from = 9;
    KilnGemRequest n{};
    check(normalize_request(&old.r, &n) && n.size == sizeof n && n.gem_holder == 0 && n.pay_from == 0 && request_valid(n),
          "request: a 56-byte (dev.29.11..14) request is kept, its appended fields 0");
    KilnGemRequest tiny = req(KILN_GEM_ACTION_SLOT);
    tiny.size = KILN_GEM_REQUEST_V1_SIZE - 4;
    check(!normalize_request(&tiny, &n), "request: shorter than the first version is refused");
    check(!normalize_request(nullptr, &n), "request: no request is refused");

    KilnGemRequest r = req(KILN_GEM_ACTION_SLOT);
    r.carrier = 2001;
    r.gem_slot = KILN_SLOT_ID(2100, 3);
    r.gem_holder = 5000;
    r.carrier_holder = 0;
    check(request_valid(r) && !request_routed(r), "holders: a gem in a chest and the carrier with the player is a plain request");
    r.pay_from = KILN_GEM_PAY_HOLDER;
    check(!request_valid(r), "payers: KILN_GEM_PAY_HOLDER without pay_holder is refused");
    r.pay_holder = 5000;
    check(request_valid(r) && request_routed(r), "payers: a paying container is a routed request");
    KilnGemRequest x = r;
    x.pay_from = KILN_GEM_PAY_PLAYER;
    check(!request_valid(x), "payers: a pay_holder without KILN_GEM_PAY_HOLDER is refused");
    x = r;
    x.pay_from = 4;
    x.pay_holder = 0;
    check(!request_valid(x), "payers: an unknown pay_from is refused");
    x = r;
    x.pay_from = KILN_GEM_PAY_BASE;
    x.pay_holder = 0;
    check(request_valid(x) && request_routed(x), "payers: base storage is a routed request");
    x.flags = KILN_GEM_FREE;
    check(request_valid(x) && !request_routed(x), "payers: a free action pays nothing, so it routes nothing");
    x.flags = KILN_GEM_COST;
    x.cost_item = 7;
    x.cost_count = 3;
    check(!request_valid(x), "payers: a replaced cost with another payer is refused (the replacement is the player's)");
    x = r;
    x.reserved2 = 1;
    check(!request_valid(x), "request: reserved2 must be 0");
    KilnGemRequest u = req(KILN_GEM_ACTION_UNSLOT);
    u.carrier = 2001;
    u.return_to = 5000;
    check(request_valid(u) && request_routed(u), "return: an Unslot into a chest is a routed request");
    u.return_to = u.player;
    check(!request_routed(u), "return: return_to = the player routes nothing");
    KilnGemRequest rc = req(KILN_GEM_ACTION_RECYCLE);
    rc.gem_slot = KILN_SLOT_ID(5001, 0);
    rc.pay_from = KILN_GEM_PAY_BASE;
    check(request_valid(rc) && !request_routed(rc), "payers: Recycle pays nothing, its pay_from routes nothing");
    rc.return_to = 5000;
    check(request_routed(rc), "return: Recycle's essence into a chest is routed");
    KilnGemRequest ret = req(KILN_GEM_ACTION_UNSLOT);
    ret.flags = KILN_GEM_RETURN;
    ret.forge = 0;
    ret.carrier = 2001;
    check(request_valid(ret), "return: the forgeless return stays valid");
    ret.return_to = 5000;
    check(!request_valid(ret), "return: the forgeless return refuses a return_to (and every appended field)");

    // the payment spread over payers on the game's own transaction
    using P = std::vector<std::pair<uint32_t, uint32_t>>;
    PayPlan p = plan_payment(P{{10, 5}, {11, 20}, {12, 3}}, 12);
    check(p.before.size() == 1 && p.before[0].payer == 10 && p.before[0].take == 5 && p.last == 11 && p.last_take == 7 &&
              p.short_by == 0, "payers: 12 from 5 + 20: Kiln takes 5 from the first, the game's call 7 from the second");
    p = plan_payment(P{{10, 30}, {11, 20}}, 12);
    check(p.before.empty() && p.last == 10 && p.last_take == 12, "payers: one payer covers it: only the game's own call, at that payer");
    p = plan_payment(P{{10, 2}, {11, 3}}, 12);
    check(p.short_by == 7 && p.last == 11 && p.last_take == 3 + 7 && p.before.size() == 1,
          "payers: short by 7: the game's call asks the last payer for its 3 and the 7 missing (the game then rolls back)");
    p = plan_payment(P{{10, 0}, {11, 0}}, 4);
    check(p.before.empty() && p.last == 10 && p.last_take == 4 && p.short_by == 4, "payers: nobody has any: the game's call finds all of it missing");
    p = plan_payment(P{{10, 0}, {11, 9}, {12, 9}}, 9);
    check(p.before.empty() && p.last == 11 && p.last_take == 9, "payers: an empty payer is skipped");
    p = plan_payment(P{}, 9);
    check(p.last == 0 && p.before.empty(), "payers: no payers: no plan (the request ends NOT_ENOUGH before the game runs)");
    check(payers_have(P{{1, 4}, {2, 6}}) == 10, "payers: the sum of what they have");
}

KilnGemSource src(uint32_t player, uint32_t page, uint32_t index, uint32_t gem) {
    KilnGemSource s{};
    s.size = sizeof s;
    s.player = player;
    s.holder = 5000;
    s.slot = KILN_SLOT_ID(page, index);
    s.gem = gem;
    s.item = 0x1234;
    s.level = 3;
    s.lifetime_ms = 100;
    return s;
}

void sources() {
    uint64_t next = 0x1000;
    auto rng = [&] { return next++; };
    // the session each player is in now (kiln.players' handle); 0x41 for everyone but player 9, who is not in game
    auto sess = [](uint32_t player) { return player == 9 ? kNoSession : 0x41u; };
    SourceBook b;
    const char* why = "";
    KilnGemSource a[2] = {src(1, 5001, 2, 900), src(1, 5001, 3, 901)};
    check(!b.used() && b.offer(7, a, 2, 50, sess, rng, &why) && b.used(), "sources: an offer of two gems is taken; the book is in use");
    check(a[0].token == 0x1000 && a[1].token == 0x1001 && a[0].expires_ms == 150, "sources: each gets a token and its expiry (milliseconds, real time)");
    const SourceEntry* e = b.find(1, KILN_SLOT_ID(5001, 2), 120, 0x41);
    check(e && e->s.gem == 900 && e->owner == 7, "sources: the player's request naming the slot finds its offer");
    check(!b.find(2, KILN_SLOT_ID(5001, 2), 120, 0x41), "sources: another player naming the same slot finds nothing (forged)");
    check(!b.find(1, KILN_SLOT_ID(5001, 4), 120, 0x41), "sources: a slot never offered finds nothing (forged)");
    check(!b.find(1, KILN_SLOT_ID(5001, 2), 151, 0x41), "sources: an expired offer finds nothing (stale)");
    check(b.names_page(1, 5001) && !b.names_page(1, 5002) && !b.names_page(2, 5001), "sources: the pages offered to a player are known");
    check(foreign_verdict(KILN_GEM_ACTION_SLOT, e) == Foreign::Offered && foreign_verdict(KILN_GEM_ACTION_UPGRADE, e) == Foreign::Offered &&
              foreign_verdict(KILN_GEM_ACTION_RECYCLE, e) == Foreign::Offered, "sources: Insert, Upgrade and Recycle may use an offer");
    check(foreign_verdict(KILN_GEM_ACTION_UNSLOT, e) == Foreign::Refuse && foreign_verdict(KILN_GEM_ACTION_SLOT, nullptr) == Foreign::Refuse,
          "sources: an Unslot naming a foreign slot, or no offer, is refused");
    const uint64_t t = e->s.token;
    check(b.take(t) && !b.find(1, KILN_SLOT_ID(5001, 2), 120, 0x41) && !b.take(t), "sources: an offer is used once (a duplicate request finds nothing)");
    // a newer offer of the same slot replaces the old one, with a new token
    KilnGemSource again = src(1, 5001, 3, 901);
    check(b.offer(7, &again, 1, 60, sess, rng, &why) && b.size() == 1 && again.token != a[1].token &&
              b.find(1, KILN_SLOT_ID(5001, 3), 61, 0x41)->s.token == again.token, "sources: offering a slot again replaces its offer and token");
    // all or nothing
    KilnGemSource bad[2] = {src(1, 5001, 5, 902), src(1, 5001, 6, 0)};
    check(!b.offer(7, bad, 2, 60, sess, rng, &why) && b.size() == 1, "sources: one bad entry refuses the whole offer");
    KilnGemSource s = src(1, 5001, 1, 903);
    s.holder = 1;
    check(!source_valid(s), "sources: the player as the holder is refused (a container only)");
    s = src(1, 5001, 1, 903);
    s.slot = KILN_SLOT_ID(5001, 8);
    check(!source_valid(s), "sources: slot index 8 is refused");
    s = src(1, 5001, 1, 903);
    s.lifetime_ms = kMaxSourceLifetimeMs + 1;
    check(!source_valid(s), "sources: a lifetime over 120 s is refused");
    s = src(1, 5001, 1, 903);
    s.pay_from = KILN_GEM_PAY_HOLDER;
    check(!source_valid(s), "sources: KILN_GEM_PAY_HOLDER needs its container");
    s.pay_holder = 5000;
    check(source_valid(s), "sources: a paying container is fine");
    // limits
    std::vector<KilnGemSource> many;
    for (uint32_t i = 0; i < kMaxSourcesPerPlayer + 1; ++i) many.push_back(src(3, 6000 + i / 8, i % 8, 2000 + i));
    check(!b.offer(7, many.data(), static_cast<uint32_t>(many.size()), 60, sess, rng, &why), "sources: more than 256 live offers to one player are refused");
    check(b.offer(7, many.data(), kMaxSourcesPerPlayer, 60, sess, rng, &why), "sources: 256 to one player are fine");
    // Limits count live slots. Older callers may replace a slot repeatedly within one batch.
    std::vector<KilnGemSource> flood(kMaxSources + 1, src(4, 7000, 1, 3000));
    SourceBook f;
    check(f.offer(7, flood.data(), static_cast<uint32_t>(flood.size()), 60, sess, rng, &why) && f.size() == 1 &&
              flood[0].token && flood.back().token != flood[0].token && f.find(4, flood.back().slot, 61, 0x41) &&
              f.find(4, flood.back().slot, 61, 0x41)->s.token == flood.back().token,
          "sources: a large batch can replace one slot, the last token stays live");
    for (uint32_t i = 0; i < flood.size(); ++i) flood[i] = src(100 + i / 256, 7000 + i / 8, i % 8, 3000);
    check(!f.offer(7, flood.data(), static_cast<uint32_t>(flood.size()), 60, sess, rng, &why) && f.size() == 1 &&
              std::strstr(why, "more than") != nullptr, "sources: over 4096 live slots still fails atomically");
    // a broken generator (always 0 or repeating): no offer without a fresh token
    SourceBook z;
    auto zero = [] { return uint64_t{0}; };
    KilnGemSource zs = src(1, 5001, 1, 904);
    check(!z.offer(7, &zs, 1, 60, sess, zero, &why), "sources: a generator that only gives 0 offers nothing");
    // withdraw, owners, expiry
    KilnGemSource o8 = src(1, 7001, 0, 905);
    b.offer(8, &o8, 1, 60, sess, rng, &why);
    check(b.withdraw(7, 3, 0) == kMaxSourcesPerPlayer && b.find(1, KILN_SLOT_ID(7001, 0), 61, 0x41), "sources: withdraw takes one owner's offers to one player");
    b.drop_owner(8);
    check(!b.find(1, KILN_SLOT_ID(7001, 0), 61, 0x41), "sources: a mod's offers go with the mod");
    KilnGemSource o9 = src(4, 7002, 0, 906), o10 = src(4, 7002, 1, 907);
    b.offer(9, &o9, 1, 60, sess, rng, &why);
    b.offer(10, &o10, 1, 60, sess, rng, &why);
    check(b.withdraw(0, 4, 0) == 2, "sources: owner 0 withdraws every owner's offers to a player (the forge closed)");
    b.expire(60 + 100 + 10, 5);
    check(b.size() == 0, "sources: offers past their expiry (and the grace) are dropped");
    uint32_t live = b.live_for(1, 0, 0x41, [](const KilnGemSource&) {});
    check(live == 0 && b.used(), "sources: an empty book stays in use for the world (forged requests stay refused)");
    b.clear();
    check(!b.used(), "sources: a new world starts unused");

    // review 2026-11-17: an offer belongs to the player's session (the entity id is the player slot + 1: another player
    // can get it within the offer's lifetime)
    SourceBook sb;
    KilnGemSource mine = src(2, 5100, 0, 950);
    check(sb.offer(7, &mine, 1, 50, sess, rng, &why), "sessions: an offer to a player in game");
    check(sb.find(2, KILN_SLOT_ID(5100, 0), 60, 0x41) != nullptr, "sessions: the same session finds it");
    check(sb.find(2, KILN_SLOT_ID(5100, 0), 60, 0x42) == nullptr, "sessions: a new session on the same entity finds nothing (the player left, another joined)");
    check(sb.find(2, KILN_SLOT_ID(5100, 0), 60, kNoSession) == nullptr, "sessions: nobody in game on the entity finds nothing");
    KilnGemSource gone = src(9, 5100, 1, 951);
    check(!sb.offer(7, &gone, 1, 50, sess, rng, &why) && sb.size() == 1, "sessions: an offer to a player not in game is refused");
    KilnGemSource other = src(3, 5100, 2, 952);
    sb.offer(8, &other, 1, 50, sess, rng, &why);
    check(sb.live_for(2, 60, 0x41, [](const KilnGemSource&) {}) == 1 && sb.live_for(2, 60, 0x42, [](const KilnGemSource&) {}) == 0,
          "sessions: a player's live offers are those of the session now");
    check(sb.drop_player(2) == 1 && sb.find(3, KILN_SLOT_ID(5100, 2), 60, 0x41) != nullptr && sb.size() == 1,
          "sessions: a player who left loses every owner's offers, nobody else's");
    // own or foreign: the player's pages, a socket of the player's carrier
    const std::vector<uint32_t> pages{2, 6590, 6591, 6576};
    check(own_gem_slot(KILN_SLOT_ID(6591, 4), 0, false, pages), "foreign: a slot of the player's page is the player's own");
    check(own_gem_slot(KILN_SLOT_ID(6576, 0), 0, false, pages), "foreign: a worn backpack's page is the player's own");
    check(!own_gem_slot(KILN_SLOT_ID(5001, 2), 0, false, pages), "foreign: a chest's slot is not");
    check(own_gem_slot(KILN_SLOT_ID(2001, 0), 2001, true, pages), "foreign: the socket of a carrier in the player's pages is the player's own");
    check(!own_gem_slot(KILN_SLOT_ID(2001, 0), 2001, false, pages), "foreign: the socket of a carrier elsewhere (a chest's weapon) is not");
    check(own_gem_slot(0, 2001, false, pages), "foreign: no slot (Unslot) is judged by the carrier, not here");
    // review 2026-11-17: once offers are in use the carrier is judged too (a chest's weapon never takes a player's request)
    Ownership o = ownership(0, 2001, false, pages);
    check(o.foreign && o.foreign_carrier, "foreign: Unslot of a carrier outside the player's pages is foreign (the carrier)");
    o = ownership(KILN_SLOT_ID(6591, 4), 2001, false, pages);
    check(o.foreign && o.foreign_carrier, "foreign: the player's own gem into a carrier outside the player's pages is foreign");
    o = ownership(KILN_SLOT_ID(5001, 2), 2001, true, pages);
    check(o.foreign && !o.foreign_carrier, "foreign: a chest's gem into the player's own carrier is foreign by the gem only (an offer may run it)");
    o = ownership(KILN_SLOT_ID(6591, 4), 2001, true, pages);
    check(!o.foreign && !o.foreign_carrier, "foreign: the player's own gem and carrier are the player's own");
    o = ownership(KILN_SLOT_ID(2001, 0), 2001, true, pages);
    check(!o.foreign, "foreign: the socketed gem of the player's own (worn) carrier is the player's own (Upgrade, Recycle)");
    o = ownership(KILN_SLOT_ID(6591, 4), 0, false, pages);
    check(!o.foreign, "foreign: no carrier named (a loose gem's Upgrade or Recycle) is judged by the gem");
}

int main() {
    requests();
    layout();
    hold_book();
    judging();
    prechecks();
    costs();
    gifts();
    setup_block();
    payment_sites();
    base_payment();
    backpack_room();
    holders_and_payers();
    sources();
    std::printf("%s: %d failure(s)\n", failures ? "FAILED" : "PASSED", failures);
    return failures ? 1 : 0;
}
