// SPDX-License-Identifier: MIT
// unlock-pricing (0.2.0-dev.32.11): Kiln's own unlock pays what the game's own unlock pays under PlayerRules.SkillCost.
// shadow.cpp itself (its real hooks and cost_unlock) over a fake game: the game's IsUnlocked / NodeSet / Reachable /
// PointsSpent are host functions the fake kiln.hooks links as the originals. No Windows, no game; SEH is not modelled.
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <thread>
#include <vector>

static uint64_t g_test_clock_ms = 1000;
inline uint64_t GetTickCount64() { return g_test_clock_ms; }  // controllable clock for login_waits / shadow_login_waits

#include "../shadow.cpp"

static_assert(sizeof(KilnSkillsApi) == sizeof(KilnServiceHeader) + 31 * sizeof(void*));

namespace kiln::skills::shadow {
namespace {
int pass = 0, fail = 0;
#define CHECK(x) ((x) ? ++pass : (++fail, std::printf("FAIL line %d: %s\n", __LINE__, #x)))

// The fake game's tree: A (index 0, price 2, plain), B (index 1, price 3, 3 levels at level byte 0).
constexpr uint32_t A = 0x1001, B = 0x1002;
int tree_token;
void* const TREE = &tree_token;
constexpr KilnEntity kPlayer = 7, kOther = 8;

int index_of(uint32_t id) { return id == A ? 0 : id == B ? 1 : -1; }
uint16_t game_price(uint32_t id) { return id == A ? 2 : id == B ? 3 : 0; }

// An UnlockedSkillNodes: ids at +4, level bytes at +0x804 (the level in the top 3 bits); a PlayerSkillsUi: 32 mask bytes,
// then the level bytes (B's at 0).
struct Player {
    alignas(8) uint8_t list[0x904] = {};
    alignas(8) uint8_t ui[136] = {};
    void rebuild() {
        std::memset(ui, 0, sizeof ui);
        for (int i = 0; i < 256; ++i) {
            uint32_t id;
            std::memcpy(&id, list + 4 + i * 4, 4);
            const int at = index_of(id);
            const uint8_t lv = list[0x804 + i];
            if (at < 0 || !(lv >> 5)) continue;
            ui[at / 8] |= static_cast<uint8_t>(1u << (at % 8));
            if (id == B) ui[0x20] = lv;
        }
    }
};

bool game_is(uint32_t id, const uint8_t* masks, void*) {
    const int at = index_of(id);
    return at >= 0 && (masks[at / 8] >> (at % 8)) & 1;
}
void (*during_set)() = nullptr;
bool game_set(uint32_t id, uint8_t* list, bool unlock, void*) {
    if (auto fn = during_set) {
        during_set = nullptr;  // a downstream hook re-enters once, before the game's setter finishes
        fn();
    }
    if (!unlock || index_of(id) < 0) return false;
    int slot = -1, free = -1;
    for (int i = 0; i < 256; ++i) {
        uint32_t v;
        std::memcpy(&v, list + 4 + i * 4, 4);
        if (v == id) slot = i;
        if (!v && free < 0) free = i;
    }
    if (slot < 0) {
        std::memcpy(list + 4 + free * 4, &id, 4);
        list[0x804 + free] = 0x20;
        return true;
    }
    if (id != B || (list[0x804 + slot] >> 5) >= 3) return false;
    list[0x804 + slot] = static_cast<uint8_t>(list[0x804 + slot] + 0x20);
    return true;
}
bool (*custom_reach)(uint32_t, const uint8_t*, void*) = nullptr;
bool game_reach(uint32_t id, const uint8_t* masks, void* tree) {
    return custom_reach ? custom_reach(id, masks, tree) : true;
}
bool (*custom_tree_connected)(const uint8_t*, void*) = nullptr;
bool game_tree_connected(const uint8_t* ui, void* tree) {
    return custom_tree_connected ? custom_tree_connected(ui, tree) : true;
}
int32_t game_spent(const uint8_t* masks, const uint8_t* levels, void*) {
    int32_t s = 0;
    if (masks[0] & 1) s += 2;
    if (masks[0] & 2) s += (levels[0] >> 5) * 3;
    return s;
}
bool native_node(uint32_t id, void*, NativeNode* out) {
    if (index_of(id) < 0) return false;
    out->cost = game_price(id);
    out->max = id == B ? 3 : 0;
    out->level_index = 0;
    return true;
}

KilnApi api{};
KilnGateFunctionsApi gf_api{};
struct FakeSub {
    KilnHandle handle = 0;
    uint32_t func_id = 0;
    uint32_t phase = 0;
    KilnGameFuncFn fn = nullptr;
    void* user = nullptr;
    KilnGameFuncDestroyFn destroy_user = nullptr;
    KilnGameFuncDisabledFn on_disabled = nullptr;
};
std::mutex gf_mu;
std::vector<FakeSub> gf_subs;
KilnHandle gf_next_h = 1;
uint32_t gf_fail_func = 0;  // a function whose subscriptions do not install (another loader's overlapping hook)

KilnResult KILN_CALL fake_gf_subscribe(KilnOwner, const KilnGameFuncSubDesc* desc, KilnGameFuncFn fn, void* user,
                                       KilnHandle* out) {
    if (gf_fail_func && desc->func_id == gf_fail_func) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lock(gf_mu);
    const KilnHandle h = gf_next_h++;
    gf_subs.push_back({h, desc->func_id, desc->phase, fn, user, desc->destroy_user,
                       desc->size >= offsetof(KilnGameFuncSubDesc, on_disabled) + sizeof(desc->on_disabled) ? desc->on_disabled
                                                                                                           : nullptr});
    if (out) *out = h;
    return KILN_OK;
}
KilnResult KILN_CALL fake_gf_unsubscribe(KilnHandle h) {
    FakeSub removed{};
    {
        std::lock_guard lock(gf_mu);
        for (auto it = gf_subs.begin(); it != gf_subs.end(); ++it) {
            if (it->handle == h) {
                removed = *it;
                gf_subs.erase(it);
                break;
            }
        }
    }
    if (removed.handle && removed.destroy_user) removed.destroy_user(removed.user);
    return removed.handle ? KILN_OK : KILN_ERR_NOT_FOUND;
}
KilnResult KILN_CALL fake_gf_call(KilnOwner, uint32_t id, KilnCallFrame* f) {
    std::vector<FakeSub> before, after;
    {
        std::lock_guard lock(gf_mu);
        for (const auto& s : gf_subs) {
            if (s.func_id != id) continue;
            if (s.phase == KILN_GF_PHASE_BEFORE) before.push_back(s);
            else if (s.phase == KILN_GF_PHASE_AFTER) after.push_back(s);
        }
    }
    KilnGameFuncCall c{};
    c.size = sizeof c;
    c.func_id = id;
    c.frame = f;
    for (const auto& s : before) {
        c.handle = s.handle;
        s.fn(&c, s.user);
        if (c.flags & KILN_GF_CALL_CANCELLED) break;
    }
    if (!(c.flags & KILN_GF_CALL_CANCELLED)) {
        if (id == gf::skills::isUnlocked::kStableId) {
            f->rax = game_is(static_cast<uint32_t>(f->gpr[0]),
                             reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(f->gpr[1])),
                             reinterpret_cast<void*>(static_cast<uintptr_t>(f->gpr[2])))
                         ? 1u
                         : 0u;
        } else if (id == gf::skills::nodeSet::kStableId) {
            f->rax = game_set(static_cast<uint32_t>(f->gpr[0]),
                              reinterpret_cast<uint8_t*>(static_cast<uintptr_t>(f->gpr[1])), f->gpr[2] != 0,
                              reinterpret_cast<void*>(static_cast<uintptr_t>(f->gpr[3])))
                         ? 1u
                         : 0u;
        } else if (id == gf::skills::reachable::kStableId) {
            f->rax = game_reach(static_cast<uint32_t>(f->gpr[0]),
                                reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(f->gpr[1])),
                                reinterpret_cast<void*>(static_cast<uintptr_t>(f->gpr[2])))
                         ? 1u
                         : 0u;
        } else if (id == gf::skills::pointsSpent::kStableId) {
            f->rax = static_cast<uint64_t>(static_cast<uint32_t>(
                game_spent(reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(f->gpr[0])),
                           reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(f->gpr[1])),
                           reinterpret_cast<void*>(static_cast<uintptr_t>(f->gpr[2])))));
        } else if (id == gf::skills::treeConnected::kStableId) {
            f->rax = game_tree_connected(reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(f->gpr[0])),
                                         reinterpret_cast<void*>(static_cast<uintptr_t>(f->gpr[1])))
                         ? 1u
                         : 0u;
        }
    }
    for (const auto& s : after) {
        c.handle = s.handle;
        s.fn(&c, s.user);
    }
    return KILN_OK;
}
void KILN_CALL fake_log(KilnOwner, int32_t, KilnStr) {}
const void* KILN_CALL fake_service(KilnStr name, uint32_t) {
    return std::strncmp(name.ptr, KILN_GATE_FUNCTIONS_SERVICE, name.len) == 0 ? &gf_api : nullptr;
}

bool hk_reach(uint32_t id, uint8_t* ui, void* tree) {
    return gf::skills::reachable::call(1, id, ui, tree).value;
}
bool hk_set(uint32_t id, uint8_t* list, bool unlock, void* tree) {
    return gf::skills::nodeSet::call(1, id, list, unlock, tree).value;
}
int32_t hk_spent(uint8_t* masks, uint8_t* levels, void* tree) {
    return gf::skills::pointsSpent::call(1, masks, levels, tree).value;
}

gf::Subscription sub_is, sub_set_b, sub_set_a, sub_reach_b, sub_reach_a, sub_spent;

void setup() {
    gf_api.header = {sizeof gf_api, KILN_GATE_FUNCTIONS_VERSION};
    gf_api.subscribe = &fake_gf_subscribe;
    gf_api.unsubscribe = &fake_gf_unsubscribe;
    gf_api.call = &fake_gf_call;
    gf::bind(&gf_api);
    api.size = sizeof api;
    api.log = &fake_log;
    api.service = &fake_service;
    g_api = &api;
    g_owner = 1;
    g_reset_layout = {2316, 0, 4, 0x804, 256};  // this fixture's reflected native-list shape (no kiln.types service)
    sub_is = gf::skills::isUnlocked::before(1, &on_is_before, 0, 0, "IsUnlocked");
    sub_set_a = gf::skills::nodeSet::after(1, &on_set_after, 0, 0, "NodeSet");
    sub_set_b = gf::skills::nodeSet::before(1, &on_set_before, 0, 0, "NodeSet");
    sub_reach_a = gf::skills::reachable::after(1, &on_reach_after, 0, 0, "Reachable");
    sub_reach_b = gf::skills::reachable::before(1, &on_reach_before, 0, 0, "Reachable");
    sub_spent = gf::skills::pointsSpent::after(1, &on_spent_after, 0, 0, "PointsSpent");
    CHECK(sub_is.ok() && sub_set_b.ok() && sub_set_a.ok() && sub_reach_b.ok() && sub_reach_a.ok() && sub_spent.ok());
    g_level.store(1);
    set_native_cost(&native_node);
}
void teardown() {
    sub_is.reset();
    sub_set_b.reset();
    sub_set_a.reset();
    sub_reach_b.reset();
    sub_reach_a.reset();
    sub_spent.reset();
}

// A fresh player, mapped as the server world's Pre maps a real one (their components' addresses).
void fresh(Player& p, KilnEntity e) {
    t_cost_forget(KILN_WORLD_SERVER, e);
    std::memset(p.list, 0, sizeof p.list);
    p.rebuild();
    std::lock_guard lock(g_mu);
    g_server_addrs.clear();
    g_server_addrs.push_back({reinterpret_cast<uintptr_t>(p.ui), key_of(KILN_WORLD_SERVER, e)});
    g_server_addrs.push_back({reinterpret_cast<uintptr_t>(p.list), key_of(KILN_WORLD_SERVER, e)});
    publish_owners_locked();
}

int32_t spent(Player& p) {
    p.rebuild();
    return hk_spent(p.ui, p.ui + 0x20, TREE);
}
std::vector<std::pair<uint32_t, uint16_t>> rows(KilnEntity e) {
    KilnSkillsPaid out[16];
    uint32_t n = 0;
    t_cost_paid(KILN_WORLD_SERVER, e, out, 16, &n);
    std::vector<std::pair<uint32_t, uint16_t>> r;
    for (uint32_t i = 0; i < n && i < 16; ++i) r.emplace_back(out[i].node, out[i].discount);
    return r;
}

// Kiln's own unlock as kiln.progression's apply_skill makes it: in the player's scope, the game's Reachable, the price
// with the note, then the game's NodeSet on the player's own list. Returns the price it was told.
uint32_t kiln_unlock(Player& p, KilnEntity e, uint32_t id, bool note = true) {
    t_scope(KILN_WORLD_SERVER, e);
    p.rebuild();
    CHECK(hk_reach(id, p.ui, TREE));
    uint32_t paid = 0xffff;
    CHECK(t_cost_unlock(KILN_WORLD_SERVER, e, id, TREE, note ? 1 : 0, &paid) == KILN_OK);
    CHECK(hk_set(id, p.list, true, TREE));
    t_scope(0, 0);
    return paid;
}

// The game's own unlock handler (S 0xbbc60): Reachable, PointsSpent + price <= points, NodeSet, on the player's own
// components (no scope). Returns the spent sum its cost check compared.
int32_t game_unlock(Player& p, uint32_t id) {
    p.rebuild();
    CHECK(hk_reach(id, p.ui, TREE));
    const int32_t s = hk_spent(p.ui, p.ui + 0x20, TREE);
    CHECK(hk_set(id, p.list, true, TREE));
    return s;
}

void no_rule_is_the_game_price() {
    Player p;
    fresh(p, kPlayer);
    uint32_t paid = 0;
    CHECK(t_cost_unlock(KILN_WORLD_SERVER, kPlayer, A, TREE, 0, &paid) == KILN_OK && paid == 2);
    CHECK(kiln_unlock(p, kPlayer, A) == 2);
    CHECK(kiln_unlock(p, kPlayer, B) == 3);
    CHECK(rows(kPlayer).empty());  // nothing to record: every PointsSpent counts the game's prices
    CHECK(spent(p) == 5);
}

void a_factor_below_one_charges_the_discounted_price() {
    Player p;
    fresh(p, kPlayer);
    CHECK(t_cost_set(KILN_WORLD_SERVER, kPlayer, 0.5f) == KILN_OK);
    uint32_t paid = 0;
    CHECK(t_cost_unlock(KILN_WORLD_SERVER, kPlayer, A, TREE, 0, &paid) == KILN_OK && paid == 1);  // 2 x 0.5
    CHECK(t_cost_unlock(KILN_WORLD_SERVER, kPlayer, B, TREE, 0, &paid) == KILN_OK && paid == 2);  // 3 x 0.5 rounds up
    CHECK(rows(kPlayer).empty());  // a price query notes nothing
    CHECK(kiln_unlock(p, kPlayer, A) == 1);
    CHECK(rows(kPlayer) == (std::vector<std::pair<uint32_t, uint16_t>>{{A, 1}}));  // recorded as the game's unlock records it
    CHECK(spent(p) == 1);  // the player's points count what was paid
    // a level of B through the game's own unlock, then one through Kiln's: the same discount each
    CHECK(game_unlock(p, B) == 1 - 1);  // the game's cost check: spent less the pending discount
    CHECK(kiln_unlock(p, kPlayer, B) == 2);
    const auto r = rows(kPlayer);
    CHECK(r.size() == 3 && spent(p) == 1 + 2 + 2);
    // the game's and Kiln's rows of B are the same
    int b_rows = 0;
    for (auto& [n, d] : r) b_rows += n == B && d == 1;
    CHECK(b_rows == 2);
    // a factor of 0: free, recorded with the whole price
    Player z;
    fresh(z, kOther);
    CHECK(t_cost_set(KILN_WORLD_SERVER, kOther, 0.0f) == KILN_OK);
    CHECK(kiln_unlock(z, kOther, A) == 0);
    CHECK(spent(z) == 0);
    t_cost_forget(KILN_WORLD_SERVER, kOther);
    t_cost_forget(KILN_WORLD_SERVER, kPlayer);
}

void a_factor_above_one_is_the_game_price() {
    Player p;
    fresh(p, kPlayer);
    // PlayerRules.SkillCost is 0..1; kiln.skills refuses more, so the price stays the game's (cost::paid: 1 or more)
    CHECK(t_cost_set(KILN_WORLD_SERVER, kPlayer, 1.5f) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(t_cost_set(KILN_WORLD_SERVER, kPlayer, 1.0f) == KILN_OK);
    CHECK(kiln_unlock(p, kPlayer, B) == 3);
    CHECK(rows(kPlayer).empty() && spent(p) == 3);
    CHECK(cost::paid(3, 1.5f) == 3);
}

void without_the_note_nothing_is_recorded() {
    Player p;
    fresh(p, kPlayer);
    CHECK(t_cost_set(KILN_WORLD_SERVER, kPlayer, 0.5f) == KILN_OK);
    // force (no note): the game's price, no record, as before
    CHECK(kiln_unlock(p, kPlayer, A, false) == 1);
    CHECK(rows(kPlayer).empty() && spent(p) == 2);
    // a note the unlock never used ends with its scope: a later scoped NodeSet of the node records nothing
    Player s;
    fresh(s, kOther);
    CHECK(t_cost_set(KILN_WORLD_SERVER, kOther, 0.5f) == KILN_OK);
    uint32_t paid = 0;
    t_scope(KILN_WORLD_SERVER, kOther);
    CHECK(t_cost_unlock(KILN_WORLD_SERVER, kOther, A, TREE, 1, &paid) == KILN_OK && paid == 1);
    t_scope(0, 0);  // e.g. the cost check refused it
    t_scope(KILN_WORLD_SERVER, kOther);
    CHECK(hk_set(A, s.list, true, TREE));
    t_scope(0, 0);
    CHECK(rows(kOther).empty());
    // a note is for the node it named only
    t_scope(KILN_WORLD_SERVER, kOther);
    CHECK(t_cost_unlock(KILN_WORLD_SERVER, kOther, B, TREE, 1, &paid) == KILN_OK && paid == 2);
    CHECK(hk_set(B, s.list, true, TREE) && hk_set(B, s.list, true, TREE));  // the second NodeSet: the note is used up
    t_scope(0, 0);
    CHECK(rows(kOther) == (std::vector<std::pair<uint32_t, uint16_t>>{{B, 1}}));
    // a scoped Reachable (Kiln's own link check) still notes nothing by itself
    t_scope(KILN_WORLD_SERVER, kOther);
    s.rebuild();
    CHECK(hk_reach(B, s.ui, TREE));
    CHECK(hk_set(B, s.list, true, TREE));
    t_scope(0, 0);
    CHECK(rows(kOther).size() == 1);
    t_cost_forget(KILN_WORLD_SERVER, kPlayer);
    t_cost_forget(KILN_WORLD_SERVER, kOther);
}

void refusals() {
    uint32_t paid = 0;
    CHECK(t_cost_unlock(KILN_WORLD_SERVER, kPlayer, A, TREE, 0, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(t_cost_unlock(KILN_WORLD_SERVER, 0, A, TREE, 0, &paid) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(t_cost_unlock(KILN_WORLD_SERVER, kPlayer, A, nullptr, 0, &paid) == KILN_ERR_INVALID_ARGUMENT);
    // a note outside the player's scope (none, or another player's) is refused: it could ride on someone else's NodeSet
    CHECK(t_cost_unlock(KILN_WORLD_SERVER, kPlayer, A, TREE, 1, &paid) == KILN_ERR_INVALID_ARGUMENT);
    t_scope(KILN_WORLD_SERVER, kOther);
    CHECK(t_cost_unlock(KILN_WORLD_SERVER, kPlayer, A, TREE, 1, &paid) == KILN_ERR_INVALID_ARGUMENT);
    t_scope(0, 0);
    // without the shadow hooks there is no rule to apply: the caller uses the game's price, as the game's unlock does
    g_level.store(0);
    CHECK(t_cost_unlock(KILN_WORLD_SERVER, kPlayer, A, TREE, 0, &paid) == KILN_ERR_UNAVAILABLE);
    g_level.store(1);
}

void a_refused_price_request_clears_an_earlier_note() {
    Player p;
    for (int refusal = 0; refusal < 5; ++refusal) {
        fresh(p, kPlayer);
        CHECK(t_cost_set(KILN_WORLD_SERVER, kPlayer, 0.5f) == KILN_OK);
        t_scope(KILN_WORLD_SERVER, kPlayer);
        uint32_t paid = 0;
        CHECK(t_cost_unlock(KILN_WORLD_SERVER, kPlayer, A, TREE, 1, &paid) == KILN_OK && paid == 1);
        KilnResult rc = KILN_OK;
        switch (refusal) {
            case 0: rc = t_cost_unlock(KILN_WORLD_SERVER, kPlayer, B, TREE, 1, nullptr); break;
            case 1: rc = t_cost_unlock(KILN_WORLD_SERVER, 0, B, TREE, 1, &paid); break;
            case 2: rc = t_cost_unlock(KILN_WORLD_SERVER, kPlayer, B, nullptr, 1, &paid); break;
            case 3: rc = t_cost_unlock(KILN_WORLD_SERVER, kOther, B, TREE, 1, &paid); break;
            case 4:
                g_level.store(0);
                rc = t_cost_unlock(KILN_WORLD_SERVER, kPlayer, B, TREE, 1, &paid);
                g_level.store(1);
                break;
        }
        CHECK(rc == (refusal == 4 ? KILN_ERR_UNAVAILABLE : KILN_ERR_INVALID_ARGUMENT));
        CHECK(!t_kiln_unlock.on);
        CHECK(hk_set(A, p.list, true, TREE));  // not the unlock the refused request priced
        t_scope(0, 0);
        CHECK(rows(kPlayer).empty() && spent(p) == 2);
    }
    t_cost_forget(KILN_WORLD_SERVER, kPlayer);
}

void a_consumed_note_keeps_its_player_during_reentry() {
    Player p;
    fresh(p, kPlayer);
    CHECK(t_cost_set(KILN_WORLD_SERVER, kPlayer, 0.5f) == KILN_OK);
    t_scope(KILN_WORLD_SERVER, kPlayer);
    uint32_t paid = 0;
    CHECK(t_cost_unlock(KILN_WORLD_SERVER, kPlayer, A, TREE, 1, &paid) == KILN_OK && paid == 1);
    during_set = +[] {
        CHECK(!t_kiln_unlock.on);  // consumed before calling a downstream NodeSet hook
        t_scope(KILN_WORLD_SERVER, kOther);
        uint32_t other_price = 0;
        CHECK(t_cost_unlock(KILN_WORLD_SERVER, kOther, B, TREE, 0, &other_price) == KILN_OK && other_price == 3);
        t_scope(0, 0);
    };
    CHECK(hk_set(A, p.list, true, TREE));
    t_scope(0, 0);
    CHECK(rows(kPlayer) == (std::vector<std::pair<uint32_t, uint16_t>>{{A, 1}}));
    CHECK(rows(kOther).empty() && spent(p) == 1);  // the checked price, not the undiscounted price
    CHECK(!t_kiln_unlock.on);
    t_cost_forget(KILN_WORLD_SERVER, kPlayer);
}

void a_recursive_setter_cannot_reuse_the_consumed_note() {
    Player p;
    fresh(p, kPlayer);
    CHECK(t_cost_set(KILN_WORLD_SERVER, kPlayer, 0.5f) == KILN_OK);
    t_scope(KILN_WORLD_SERVER, kPlayer);
    uint32_t paid = 0;
    CHECK(t_cost_unlock(KILN_WORLD_SERVER, kPlayer, A, TREE, 1, &paid) == KILN_OK);
    static Player* target;
    target = &p;
    during_set = +[] {
        CHECK(!t_kiln_unlock.on);
        CHECK(hk_set(B, target->list, true, TREE));  // recursive NodeSet, no note of its own: full price
    };
    CHECK(hk_set(A, p.list, true, TREE));
    t_scope(0, 0);
    CHECK(rows(kPlayer) == (std::vector<std::pair<uint32_t, uint16_t>>{{A, 1}}));
    CHECK(spent(p) == 1 + 3);
    target = nullptr;
    t_cost_forget(KILN_WORLD_SERVER, kPlayer);
}

void a_note_cannot_cross_a_node_player_world_or_thread() {
    Player p, other;
    uint32_t paid = 0;
    for (int boundary = 0; boundary < 5; ++boundary) {
        fresh(p, kPlayer);
        CHECK(t_cost_set(KILN_WORLD_SERVER, kPlayer, 0.5f) == KILN_OK);
        t_scope(KILN_WORLD_SERVER, kPlayer);
        CHECK(t_cost_unlock(KILN_WORLD_SERVER, kPlayer, A, TREE, 1, &paid) == KILN_OK);
        if (boundary == 0) {
            CHECK(hk_set(B, p.list, true, TREE));  // another node consumes but never uses A's note
            CHECK(hk_set(A, p.list, true, TREE));
        } else if (boundary == 1) {
            t_scope(KILN_WORLD_SERVER, kOther);
            CHECK(hk_set(A, other.list, true, TREE));
            CHECK(rows(kOther).empty());
        } else if (boundary == 2) {
            t_scope(KILN_WORLD_CLIENT, kPlayer);
            CHECK(hk_set(A, p.list, true, TREE));
            CHECK(!cost_of(key_of(KILN_WORLD_CLIENT, kPlayer)));
        } else if (boundary == 3) {
            bool ok = false;
            std::thread worker([&] { ok = hk_set(A, p.list, true, TREE); });
            worker.join();
            CHECK(ok);  // the other thread had no note or scope
        } else {
            CHECK(!hk_set(0xffffffffu, p.list, true, TREE));  // a refused setter also consumes the note
            CHECK(!t_kiln_unlock.on);
            CHECK(hk_set(A, p.list, true, TREE));
        }
        t_scope(0, 0);
        CHECK(rows(kPlayer).empty());
    }
    t_cost_forget(KILN_WORLD_SERVER, kPlayer);
}

void a_former_shadow_node_replaces_old_rows_at_the_current_factor() {
    Player p;
    fresh(p, kPlayer);  // B is native now: its old shadow levels no longer enter PointsSpent
    const KilnSkillsPaid old[] = {{B, 3, 0}, {B, 3, 0}};  // two levels once taken for free
    CHECK(t_cost_paid_set(KILN_WORLD_SERVER, kPlayer, old, 2) == KILN_OK);
    CHECK(t_cost_set(KILN_WORLD_SERVER, kPlayer, 0.5f) == KILN_OK);
    CHECK(spent(p) == 0);  // old rows of a node not taken in this tree are not counted
    const int32_t total = 4;
    for (int step = 0; step < 3; ++step) {
        t_scope(KILN_WORLD_SERVER, kPlayer);
        uint32_t paid = 0;
        CHECK(t_cost_unlock(KILN_WORLD_SERVER, kPlayer, B, TREE, 1, &paid) == KILN_OK && paid == 2);
        const int32_t before = spent(p);
        if (before + paid <= static_cast<uint32_t>(total)) {
            CHECK(hk_set(B, p.list, true, TREE));
            CHECK(spent(p) == before + static_cast<int32_t>(paid));
        } else {
            CHECK(step == 2 && before == total);  // the next non-force Unlock refuses, no level or row added
        }
        t_scope(0, 0);
    }
    CHECK(rows(kPlayer) == (std::vector<std::pair<uint32_t, uint16_t>>{{B, 1}, {B, 1}}));
    CHECK(spent(p) == total);
    t_cost_forget(KILN_WORLD_SERVER, kPlayer);
}

void the_game_unlock_is_unchanged() {
    Player p;
    fresh(p, kPlayer);
    CHECK(t_cost_set(KILN_WORLD_SERVER, kPlayer, 0.5f) == KILN_OK);
    CHECK(game_unlock(p, A) == -1);  // 0 spent less A's pending discount of 1: the check compares -1 + 2 <= points
    CHECK(rows(kPlayer) == (std::vector<std::pair<uint32_t, uint16_t>>{{A, 1}}));
    CHECK(spent(p) == 1);
    t_cost_forget(KILN_WORLD_SERVER, kPlayer);
}

void nested_higher_priority_cancel_keeps_outer_frame() {
    Player p;
    fresh(p, kPlayer);
    CHECK(t_cost_set(KILN_WORLD_SERVER, kPlayer, 0.5f) == KILN_OK);
    static Player* gp = &p;
    // Simulate a higher-priority before handler cancelling a nested nodeSet for node B while A is mid-unlock:
    // on_set_before is skipped for B, yet on_set_after runs with cancelled=true. Frame-matched popping must leave
    // A's frame untouched so A's discount is still recorded.
    during_set = [] {
        KilnCallFrame nf{};
        nf.gpr[0] = B;
        nf.gpr[1] = reinterpret_cast<uintptr_t>(gp->list);
        nf.gpr[2] = 1;
        nf.gpr[3] = reinterpret_cast<uintptr_t>(TREE);
        nf.rax = 0;
        KilnGameFuncCall nc{};
        nc.size = sizeof nc;
        nc.func_id = gf::skills::nodeSet::kStableId;
        nc.frame = &nf;
        nc.flags = KILN_GF_CALL_CANCELLED;
        gf::skills::nodeSet::AfterEvent aev(&nc);
        on_set_after(aev);
        CHECK(t_node_set.depth == 1);
    };
    CHECK(game_unlock(p, A) == -1);
    CHECK(t_node_set.depth == 0);
    CHECK(rows(kPlayer) == (std::vector<std::pair<uint32_t, uint16_t>>{{A, 1}}));
    CHECK(spent(p) == 1);
    t_cost_forget(KILN_WORLD_SERVER, kPlayer);
}

void lazy_shadow_hooks_arm_and_disarm() {
    // Run after teardown(): gf_subs is empty and init() owns lazy subscriptions.
    CHECK(gf_subs.empty());
    static uint32_t fake_side = KILN_SIDE_SERVER;
    gf_api.state = +[](uint32_t) -> uint32_t { return KILN_GF_STATE_RESOLVED; };
    api.side = +[]() -> uint32_t { return fake_side; };
    api.feature = +[](KilnStr) -> bool { return true; };
    api.constant = +[](KilnStr, int64_t* out) -> KilnResult {
        if (out) *out = 0x80;
        return KILN_OK;
    };

    auto sub_count = []() -> size_t {
        std::lock_guard lock(gf_mu);
        return gf_subs.size();
    };
    auto has_ui_sub = []() -> bool {
        std::lock_guard lock(gf_mu);
        for (const auto& s : gf_subs)
            if (s.func_id == gf::skills::treeUi::kStableId) return true;
        return false;
    };
    auto phase_pos = [](uint32_t fid, uint32_t phase) -> int {
        std::lock_guard lock(gf_mu);
        for (size_t i = 0; i < gf_subs.size(); ++i)
            if (gf_subs[i].func_id == fid && gf_subs[i].phase == phase) return static_cast<int>(i);
        return -1;
    };

    // Server side: init arms 0 hooks when neither shadow nodes nor cost modifiers exist.
    fake_side = KILN_SIDE_SERVER;
    CHECK(init(&api, 1));
    CHECK(level() == 1);
    CHECK(sub_count() == 0);

    // Registering a shadow node arms the 8 core server hooks + 1 optional TreeConnected hook = 9, with after before before.
    ShadowNode sn{};
    sn.id = 0x9001u;
    sn.cost = 2;
    sn.max_level = 1;
    set_tree({sn});
    CHECK(sub_count() == 9);
    CHECK(bridges_enabled());
    CHECK(phase_pos(gf::skills::nodeSet::kStableId, KILN_GF_PHASE_AFTER) >= 0);
    CHECK(phase_pos(gf::skills::nodeSet::kStableId, KILN_GF_PHASE_AFTER) <
          phase_pos(gf::skills::nodeSet::kStableId, KILN_GF_PHASE_BEFORE));
    CHECK(phase_pos(gf::skills::reachable::kStableId, KILN_GF_PHASE_AFTER) <
          phase_pos(gf::skills::reachable::kStableId, KILN_GF_PHASE_BEFORE));
    CHECK(phase_pos(gf::skills::reset::kStableId, KILN_GF_PHASE_AFTER) <
          phase_pos(gf::skills::reset::kStableId, KILN_GF_PHASE_BEFORE));

    // Removing all shadow nodes disarms all 9 hooks.
    set_tree({});
    CHECK(sub_count() == 0);

    // Registering a cost modifier arms the 8 core hooks (no TreeConnected without shadow nodes); forgetting it disarms them.
    CHECK(t_cost_set(KILN_WORLD_SERVER, kPlayer, 0.5f) == KILN_OK);
    CHECK(sub_count() == 8);
    CHECK(t_cost_forget(KILN_WORLD_SERVER, kPlayer) == KILN_OK);
    CHECK(sub_count() == 0);

    // Client side: init arms 0 hooks; cost modifier alone does not arm treeUi or TreeConnected; shadow nodes arm both.
    fake_side = KILN_SIDE_CLIENT;
    CHECK(init(&api, 1));
    CHECK(level() == 2);
    CHECK(sub_count() == 0);
    CHECK(t_cost_client(0.5f, 0) == KILN_OK);
    CHECK(sub_count() == 8);
    CHECK(!has_ui_sub());
    set_tree({sn});
    CHECK(sub_count() == 10);
    CHECK(has_ui_sub());
    set_tree({});
    CHECK(sub_count() == 8);
    CHECK(!has_ui_sub());
    CHECK(t_cost_client(1.0f, 0) == KILN_OK);
    CHECK(sub_count() == 0);
}

uint32_t g_test_side = KILN_SIDE_SERVER;
size_t lazy_sub_count() {
    std::lock_guard lock(gf_mu);
    return gf_subs.size();
}
void use_side(uint32_t side) {
    g_test_side = side;
    api.side = +[]() -> uint32_t { return g_test_side; };
}

void a_hook_that_does_not_install_leaves_the_build_without_shadow_nodes() {
    // A server whose NodeSet hook does not install: the build is told before it places any shadow node.
    use_side(KILN_SIDE_SERVER);
    CHECK(init(&api, 1));
    CHECK(level() == 1);
    gf_fail_func = gf::skills::nodeSet::kStableId;
    CHECK(!prepare_tree());
    CHECK(level() == 0);
    CHECK(lazy_sub_count() == 0);  // all or nothing
    CHECK(!why_off().empty());
    set_tree({});  // the build placed none
    CHECK(lazy_sub_count() == 0);
    // A cost rule whose hooks do not arm is refused, not taken silently.
    CHECK(init(&api, 1));
    CHECK(level() == 1);
    CHECK(t_cost_set(KILN_WORLD_SERVER, kPlayer, 0.5f) == KILN_ERR_UNAVAILABLE);
    CHECK(level() == 0);
    CHECK(lazy_sub_count() == 0);
    gf_fail_func = 0;
    CHECK(t_cost_forget(KILN_WORLD_SERVER, kPlayer) == KILN_OK);

    // A client whose skill-tree screen hook does not install: no shadow nodes on this client either.
    use_side(KILN_SIDE_CLIENT);
    CHECK(init(&api, 1));
    CHECK(level() == 2);
    gf_fail_func = gf::skills::treeUi::kStableId;
    CHECK(!prepare_tree());
    CHECK(level() == 0);
    CHECK(lazy_sub_count() == 0);
    set_tree({});
    gf_fail_func = 0;

    // When they install, prepare_tree holds them until set_tree says whether the build placed shadow nodes.
    CHECK(init(&api, 1));
    CHECK(prepare_tree());
    CHECK(lazy_sub_count() == 10);
    set_tree({});
    CHECK(lazy_sub_count() == 0);
    ShadowNode sn{};
    sn.id = 0x9001u;
    sn.cost = 2;
    sn.max_level = 1;
    CHECK(prepare_tree());
    set_tree({sn});
    CHECK(lazy_sub_count() == 10);
    set_tree({});
    CHECK(lazy_sub_count() == 0);
}

void fire_disabled(uint32_t func_id) {
    std::vector<FakeSub> hit;
    {
        std::lock_guard lock(gf_mu);
        for (const auto& s : gf_subs)
            if (s.func_id == func_id) hit.push_back(s);
    }
    for (const auto& s : hit)
        if (s.on_disabled) s.on_disabled(s.handle, s.user);  // the core: once per subscription, outside its locks
}

void a_faulted_hook_is_never_armed_again() {
    use_side(KILN_SIDE_SERVER);
    CHECK(init(&api, 1));
    ShadowNode sn{};
    sn.id = 0x9001u;
    sn.cost = 2;
    sn.max_level = 1;
    set_tree({sn});
    CHECK(lazy_sub_count() == 9);
    fire_disabled(gf::skills::nodeSet::kStableId);  // Kiln switched NodeSet's subscriptions off after a fault, for good
    CHECK(level() == 0);
    CHECK(!bridges_enabled());
    CHECK(why_off().find("faulted") != std::string::npos);
    set_tree({});
    CHECK(lazy_sub_count() == 9);  // never disarmed: what survived still answers for the tree already served
    set_tree({sn});
    CHECK(lazy_sub_count() == 9);  // and never subscribed again
    CHECK(!prepare_tree());        // the next build places no shadow node
    set_tree({});
    CHECK(init(&api, 1));  // a restart starts clean
    CHECK(lazy_sub_count() == 0);
    CHECK(level() == 1);
}

void a_note_does_not_outlive_a_disarm() {
    use_side(KILN_SIDE_SERVER);
    CHECK(init(&api, 1));
    Player p;
    fresh(p, kPlayer);
    CHECK(t_cost_set(KILN_WORLD_SERVER, kPlayer, 0.5f) == KILN_OK);  // arms
    CHECK(lazy_sub_count() == 8);
    p.rebuild();
    CHECK(hk_reach(A, p.ui, TREE));  // the game's handler: Reachable notes A's discount on this thread
    CHECK(t_pending.on);
    CHECK(t_cost_forget(KILN_WORLD_SERVER, kPlayer) == KILN_OK);  // no rule left: disarmed
    CHECK(lazy_sub_count() == 0);
    CHECK(t_cost_set(KILN_WORLD_SERVER, kPlayer, 0.5f) == KILN_OK);  // armed again
    CHECK(lazy_sub_count() == 8);
    CHECK(hk_set(A, p.list, true, TREE));  // a NodeSet with no Reachable since the disarm (Kiln's own, unscoped)
    CHECK(rows(kPlayer).empty());          // the note from before the disarm is not taken
    CHECK(t_cost_forget(KILN_WORLD_SERVER, kPlayer) == KILN_OK);
    CHECK(lazy_sub_count() == 0);
}

void bidirectional_bridges_unlock_unlearn_and_fallback() {
    use_side(KILN_SIDE_SERVER);
    CHECK(init(&api, 1));
    // Native graph: R (idx 2, root) -> A (idx 0, cost 2, plain) -> B (idx 1, cost 3, max 3).
    constexpr uint32_t R = 0x1000u;
    constexpr uint32_t S = 0x9100u;
    std::vector<RepairNode> rnodes;
    {
        RepairNode nA{};
        nA.id = A;
        nA.type = kPassive;
        nA.links = {R, B};
        RepairNode nB{};
        nB.id = B;
        nB.type = kPassive;
        nB.max_level = 3;
        nB.links = {A};
        RepairNode nR{};
        nR.id = R;
        nR.type = kRoot;
        nR.links = {A};
        rnodes = {nA, nB, nR};  // indices 0=A, 1=B, 2=R matching index_of()
    }
    auto ng = std::make_shared<const repair::Graph>(repair::make_graph(rnodes));
    ShadowNode sn{};
    sn.id = S;
    sn.cost = 2;
    sn.max_level = 0;
    sn.from.push_back({R, true});
    sn.to.push_back(B);
    set_tree({sn}, ng);
    CHECK(bridges_enabled() && !shadow_to_native_blocked());

    // Native game Reachable: A is next to root R; B is reachable natively ONLY if A is unlocked (and B < max 3).
    custom_reach = +[](uint32_t id, const uint8_t* masks, void*) -> bool {
        if (id == A) return !(masks[0] & 1);
        if (id == B) {
            if (masks[0] & 2) return (masks[0x20] >> 5) < 3;
            return (masks[0] & 1) != 0;
        }
        return false;
    };
    // Native TreeConnected: B without A is disconnected.
    custom_tree_connected = +[](const uint8_t* ui, void*) -> bool {
        const bool hasA = (ui[0] & 1) != 0;
        const bool hasB = (ui[0] & 2) != 0;
        return !hasB || hasA;
    };

    Player p;
    fresh(p, kPlayer);
    // Before learning shadow bridge S: B is NOT reachable.
    CHECK(!hk_reach(B, p.ui, TREE));
    // Learn shadow bridge S (linked to root R):
    CHECK(hk_reach(S, p.ui, TREE));
    CHECK(hk_set(S, p.list, true, TREE));
    // With S learned and bridges ON: B becomes reachable (and SkillCost discount applies through Reachable -> NodeSet!).
    CHECK(t_cost_set(KILN_WORLD_SERVER, kPlayer, 0.5f) == KILN_OK);
    CHECK(hk_reach(B, p.ui, TREE));
    CHECK(t_pending.on && t_pending.node == B && t_pending.discount == 1);  // 3 * 0.5 = 2 paid, 1 discount
    CHECK(hk_set(B, p.list, true, TREE));
    p.rebuild();
    CHECK(rows(kPlayer) == (std::vector<std::pair<uint32_t, uint16_t>>{{B, 1}}));
    // Max out B (levels 2 and 3), then confirm maxed B stays Reachable == false even next to learned S!
    CHECK(hk_set(B, p.list, true, TREE));
    CHECK(hk_set(B, p.list, true, TREE));
    p.rebuild();
    CHECK(!hk_reach(B, p.ui, TREE));

    // TreeConnected hook passes for B anchored solely by shadow bridge S (A is NOT unlocked)!
    CHECK(gf::skills::treeConnected::call(1, p.ui, TREE).value);

    // Unlearning sole shadow bridge S while B is learned (and A is locked) MUST be refused by both NodeSet and t_linked!
    int32_t linked_ok = 1;
    CHECK(t_linked(KILN_WORLD_SERVER, kPlayer, p.ui, TREE, S, &linked_ok) == KILN_OK && linked_ok == 0);
    CHECK(!hk_set(S, p.list, false, TREE));

    // Learn alternate vanilla anchor A: now S CAN be unlearned cleanly!
    CHECK(hk_set(A, p.list, true, TREE));
    p.rebuild();
    CHECK(t_linked(KILN_WORLD_SERVER, kPlayer, p.ui, TREE, S, &linked_ok) == KILN_OK && linked_ok == 1);
    CHECK(hk_set(S, p.list, false, TREE));

    // Re-learn S and test bridge_state remote override + client_world_stopping().
    CHECK(hk_set(S, p.list, true, TREE));
    int32_t active = 0;
    CHECK(t_bridge_state(0, 0, &active) == KILN_OK && active == 1);
    CHECK(t_bridge_state(1, 0, nullptr) == KILN_OK);
    CHECK(shadow_to_native_blocked());  // remote server said bridges OFF
    CHECK(t_bridge_state(1, 1, nullptr) == KILN_OK);
    CHECK(!shadow_to_native_blocked());
    client_world_stopping();
    CHECK(g_remote_bridges.load() == -1 && !shadow_to_native_blocked());

    // Mid-session TreeConnected fault turns bridges OFF while keeping core shadow hooks alive, and Dekker guard
    // prevents sync_shadow_hooks_locked() from resurrecting g_bridges_on = true.
    fire_disabled(gf::skills::treeConnected::kStableId);
    CHECK(!bridges_enabled() && shadow_to_native_blocked() && level() == 1);
    set_tree({sn}, ng);  // calls sync_shadow_hooks_locked()
    CHECK(!bridges_enabled());
    // With bridges faulted off, locked B next to learned S is NOT opened by Reachable:
    Player p2;
    fresh(p2, kOther);
    CHECK(hk_set(S, p2.list, true, TREE));
    CHECK(!hk_reach(B, p2.ui, TREE));

    // TreeConnected unavailable at init/arm: core shadow hooks STILL install (8 hooks), bridges stay OFF.
    t_cost_forget(KILN_WORLD_SERVER, kPlayer);
    set_tree({});
    gf_fail_func = gf::skills::treeConnected::kStableId;
    CHECK(init(&api, 1));
    set_tree({sn}, ng);
    CHECK(level() == 1 && lazy_sub_count() == 8 && !bridges_enabled() && shadow_to_native_blocked());
    gf_fail_func = 0;

    custom_reach = nullptr;
    custom_tree_connected = nullptr;
    set_tree({});
    CHECK(init(&api, 1));
}

void shadow_login_waits_and_blocker4_timeouts() {
    use_side(KILN_SIDE_SERVER);
    CHECK(init(&api, 1));
    ShadowNode sn{};
    sn.id = 0x9200u;
    sn.cost = 1;
    sn.from.push_back({0x1000u, true});
    set_tree({sn});
    CHECK(bridges_enabled());

    Player p;
    fresh(p, kPlayer);
    // Mark kPlayer as recorded (a joined player in kiln.players, not a lab template).
    {
        std::lock_guard lock(g_wait_mu);
        g_recorded.clear();
        g_recorded.insert(key_of(KILN_WORLD_SERVER, kPlayer));
        g_shadow_given.clear();
        g_shadow_waiting.clear();
    }

    // 1. Empty list (new character / lab template): never waits.
    g_test_clock_ms = 10000;
    CHECK(!shadow_login_waits(p.list));

    // 2. Non-empty list of recorded player: waits until t_set(0, kPlayer, ...) marks given.
    std::memcpy(p.list + 4, &A, 4);
    p.list[0x804] = 0x20;
    CHECK(shadow_login_waits(p.list));
    g_test_clock_ms += 500;
    CHECK(shadow_login_waits(p.list));
    // Clock rewind does not underflow into instant timeout:
    g_test_clock_ms = 9000;
    CHECK(shadow_login_waits(p.list));
    CHECK(t_set(KILN_WORLD_SERVER, kPlayer, nullptr, 0) == KILN_OK);
    CHECK(!shadow_login_waits(p.list));  // given!

    // 3. Mapped timeout after kWaitMs (10 s) gives up; Blocker #4: transitioning that same ECS slot to unmapped
    // (key == 0) MUST reset the timeout and wait again for the new unmapped player!
    {
        std::lock_guard lock(g_wait_mu);
        g_shadow_given.clear();
        g_shadow_waiting.clear();
    }
    g_test_clock_ms = 20000;
    CHECK(shadow_login_waits(p.list));
    g_test_clock_ms += 10001;
    CHECK(!shadow_login_waits(p.list));  // timed out (mapped kShadowGaveUp)
    CHECK(!shadow_login_waits(p.list));  // stays given up while mapped
    // Now drop p.list from g_server_addrs (unmapped slot reuse):
    {
        std::lock_guard lock(g_mu);
        g_server_addrs.clear();
        publish_owners_locked();
    }
    g_test_clock_ms += 100;
    CHECK(shadow_login_waits(p.list));  // Blocker #4: mapped -> unmapped transition resets wait!
    // Unmapped wait times out after kUnmappedMs (2000 ms):
    g_test_clock_ms += 2001;
    CHECK(!shadow_login_waits(p.list));
    CHECK(!shadow_login_waits(p.list));  // still within kUnmappedMs of last_seen -> stays gave up
    // Blocker #4: idle > kUnmappedMs later, next player reusing that unmapped slot resets and waits again!
    g_test_clock_ms += 2500;
    CHECK(shadow_login_waits(p.list));

    // 4. Blocker #4: pre_server() prunes stale unmapped kShadowGaveUp entries!
    g_test_clock_ms += 2001;
    CHECK(!shadow_login_waits(p.list));  // now kShadowGaveUp unmapped
    g_test_clock_ms += 2500;
    {
        std::lock_guard lock(g_wait_mu);
        prune_shadow_waiting_locked(g_test_clock_ms, true);
        CHECK(g_shadow_waiting.empty());
    }

    set_tree({});
    CHECK(init(&api, 1));
}

void perf_lane1_idle_pre_gating() {
    use_side(KILN_SIDE_SERVER);
    CHECK(init(&api, 1));
    set_tree({});
    CHECK(t_cost_wait(0) == KILN_OK);
    {
        std::lock_guard lock(g_wait_mu);
        g_recorded.clear();
        g_shadow_given.clear();
        g_shadow_waiting.clear();
        g_has_recorded.store(false, std::memory_order_release);
    }

    static int find_calls = 0;
    static int client_state_calls = 0;
    find_calls = 0;
    client_state_calls = 0;
    KilnWorldApi fake_w{};
    fake_w.header = {sizeof fake_w, KILN_WORLD_VERSION};
    fake_w.find = +[](uint32_t, KilnEntity*, uint32_t, uint32_t* n) -> KilnResult {
        ++find_calls;
        if (n) *n = 0;
        return KILN_OK;
    };
    fake_w.entity_count = +[]() -> uint32_t { return 1; };
    fake_w.component = +[](KilnEntity, uint32_t, uint32_t*) -> const void* { return nullptr; };
    KilnClientApi fake_c{};
    fake_c.header = {sizeof fake_c, KILN_CLIENT_VERSION};
    fake_c.state = +[](KilnClientState* st) -> KilnResult {
        ++client_state_calls;
        if (st) st->local_player = 0;
        return KILN_OK;
    };
    W = &fake_w;
    C = &fake_c;
    P = nullptr;
    g_has_get_component = true;

    // Idle: pre_server() and pre_client() bail immediately with ZERO world/client calls!
    CHECK(!g_shadow_active.server() && !g_shadow_active.client());
    g_client_key.store(key_of(KILN_WORLD_CLIENT, kPlayer), std::memory_order_release);
    pre_server();
    pre_client();
    CHECK(find_calls == 0);
    CHECK(client_state_calls == 0);
    CHECK(g_client_key.load() == 0);  // cleared on idle pre_client()
    CHECK(g_server_scan_stale.load());

    // Activate via a shadow node: next pre_server() runs scan and clears g_server_scan_stale!
    ShadowNode sn{};
    sn.id = 0x9300u;
    sn.cost = 1;
    set_tree({sn});
    CHECK(g_shadow_active.server() && g_shadow_active.client());
    pre_server();
    CHECK(find_calls == 1 && !g_server_scan_stale.load());
    pre_client();
    CHECK(client_state_calls == 1);

    // Go idle again: pre_server() bails without walking and marks scan stale again.
    set_tree({});
    CHECK(!g_shadow_active.server());
    pre_server();
    CHECK(find_calls == 1 && g_server_scan_stale.load());

    W = nullptr;
    C = nullptr;
    g_has_get_component = false;
}
}  // namespace
}  // namespace kiln::skills::shadow

int main() {
    using namespace kiln::skills::shadow;
    setup();
    no_rule_is_the_game_price();
    a_factor_below_one_charges_the_discounted_price();
    a_factor_above_one_is_the_game_price();
    without_the_note_nothing_is_recorded();
    refusals();
    a_refused_price_request_clears_an_earlier_note();
    a_consumed_note_keeps_its_player_during_reentry();
    a_recursive_setter_cannot_reuse_the_consumed_note();
    a_note_cannot_cross_a_node_player_world_or_thread();
    a_former_shadow_node_replaces_old_rows_at_the_current_factor();
    the_game_unlock_is_unchanged();
    nested_higher_priority_cancel_keeps_outer_frame();
    teardown();
    lazy_shadow_hooks_arm_and_disarm();
    a_hook_that_does_not_install_leaves_the_build_without_shadow_nodes();
    a_faulted_hook_is_never_armed_again();
    a_note_does_not_outlive_a_disarm();
    bidirectional_bridges_unlock_unlearn_and_fallback();
    shadow_login_waits_and_blocker4_timeouts();
    perf_lane1_idle_pre_gating();
    std::printf("test_unlock_cost: %d PASS, %d FAIL\n", pass, fail);
    return fail ? 1 : 0;
}
