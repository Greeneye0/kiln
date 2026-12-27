// SPDX-License-Identifier: MIT
// unlock-pricing (0.2.0-dev.32.11): Kiln's own unlock pays what the game's own unlock pays under PlayerRules.SkillCost.
// shadow.cpp itself (its real hooks and cost_unlock) over a fake game: the game's IsUnlocked / NodeSet / Reachable /
// PointsSpent are host functions the fake kiln.hooks links as the originals. No Windows, no game; SEH is not modelled.
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <set>
#include <thread>
#include <vector>

inline uint64_t g_fake_tick_ms = 0;
inline uint64_t GetTickCount64() { return g_fake_tick_ms; }  // the fake windows.h lacks it (login_waits / shadow_login_waits)

#include "../shadow.cpp"

namespace kiln::skills::shadow {
namespace {
int pass = 0, fail = 0;
#define CHECK(x) ((x) ? ++pass : (++fail, std::printf("FAIL line %d: %s\n", __LINE__, #x)))

// The fake game's tree: A (index 0, price 2, plain), B (index 1, price 3, 3 levels at level byte 0).
constexpr uint32_t A = 0x1001, B = 0x1002;
int tree_token;
void* const TREE = &tree_token;
constexpr KilnEntity kPlayer = 7, kOther = 8;

uint16_t g_price_a = 2, g_price_b = 3;
int index_of(uint32_t id) { return id == A ? 0 : id == B ? 1 : -1; }
uint16_t game_price(uint32_t id) { return id == A ? g_price_a : id == B ? g_price_b : 0; }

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

bool (*is_override)(uint32_t, const uint8_t*, void*) = nullptr;
bool game_is(uint32_t id, const uint8_t* masks, void* tree) {
    if (is_override) return is_override(id, masks, tree);
    const int at = index_of(id);
    return at >= 0 && (masks[at / 8] >> (at % 8)) & 1;
}
void (*during_set)() = nullptr;
bool (*set_override)(uint32_t, uint8_t*, bool, void*) = nullptr;
bool game_set(uint32_t id, uint8_t* list, bool unlock, void* tree) {
    if (set_override) return set_override(id, list, unlock, tree);
    if (auto fn = during_set) {
        during_set = nullptr;  // a downstream hook re-enters once, before the game's setter finishes
        fn();
    }
    if (index_of(id) < 0) return false;
    int slot = -1, free = -1;
    for (int i = 0; i < 256; ++i) {
        uint32_t v;
        std::memcpy(&v, list + 4 + i * 4, 4);
        if (v == id) slot = i;
        if (!v && free < 0) free = i;
    }
    if (!unlock) {
        if (slot < 0) return false;
        const uint8_t lv = list[0x804 + slot] >> 5;
        if (lv == 0) return false;
        if (lv <= 1) {
            const uint32_t zero = 0;
            std::memcpy(list + 4 + slot * 4, &zero, 4);
            list[0x804 + slot] = 0;
        } else {
            list[0x804 + slot] = static_cast<uint8_t>((lv - 1) << 5);
        }
        return true;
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
bool (*reach_override)(uint32_t, const uint8_t*, void*) = nullptr;
bool game_reach(uint32_t id, const uint8_t* ui, void* tree) {
    return reach_override ? reach_override(id, ui, tree) : true;
}
bool (*connected_override)(const uint8_t*, void*) = nullptr;
bool game_connected(const uint8_t* ui, void* tree) {
    return connected_override ? connected_override(ui, tree) : true;
}
int32_t game_spent(const uint8_t* masks, const uint8_t* levels, void*) {
    int32_t s = 0;
    if (masks[0] & 1) s += g_price_a;
    if (masks[0] & 2) s += (levels[0] >> 5) * g_price_b;
    return s;
}
bool (*native_node_override)(uint32_t, void*, NativeNode*) = nullptr;
bool native_node(uint32_t id, void* tree, NativeNode* out) {
    if (native_node_override) return native_node_override(id, tree, out);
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
uint32_t gf_fault_during_subscribe = 0;  // fires on_disabled synchronously inside subscribe (Dekker race test)

KilnResult KILN_CALL fake_gf_subscribe(KilnOwner, const KilnGameFuncSubDesc* desc, KilnGameFuncFn fn, void* user,
                                       KilnHandle* out) {
    if (gf_fail_func && desc->func_id == gf_fail_func) return KILN_ERR_UNAVAILABLE;
    KilnGameFuncDisabledFn cb =
        desc->size >= offsetof(KilnGameFuncSubDesc, on_disabled) + sizeof(desc->on_disabled) ? desc->on_disabled : nullptr;
    KilnHandle h = 0;
    {
        std::lock_guard lock(gf_mu);
        h = gf_next_h++;
        gf_subs.push_back({h, desc->func_id, desc->phase, fn, user, desc->destroy_user, cb});
    }
    if (out) *out = h;
    if (gf_fault_during_subscribe && desc->func_id == gf_fault_during_subscribe && cb) cb(h, user);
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
            f->rax = game_connected(reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(f->gpr[0])),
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
std::vector<std::string>* g_capture_logs = nullptr;
void KILN_CALL fake_log(KilnOwner, int32_t, KilnStr msg) {
    if (g_capture_logs && msg.ptr) g_capture_logs->emplace_back(msg.ptr, msg.len);
}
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
bool hk_connected(uint8_t* ui, void* tree) {
    return gf::skills::treeConnected::call(1, ui, tree).value;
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

    // Registering a shadow node arms the 8 core server hooks + optional TreeConnected hook (9 total),
    // with after before before on every paired hook.
    ShadowNode sn{};
    sn.id = 0x9001u;
    sn.cost = 2;
    sn.max_level = 1;
    set_tree({sn});
    CHECK(sub_count() == 9);
    CHECK(bridges_enabled() && !shadow_to_native_blocked());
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
    CHECK(!bridges_enabled() && !shadow_to_native_blocked());

    // Registering a cost modifier alone arms only the 8 core hooks (no TreeConnected); forgetting it disarms them.
    CHECK(t_cost_set(KILN_WORLD_SERVER, kPlayer, 0.5f) == KILN_OK);
    CHECK(sub_count() == 8);
    CHECK(!bridges_enabled());
    CHECK(t_cost_forget(KILN_WORLD_SERVER, kPlayer) == KILN_OK);
    CHECK(sub_count() == 0);

    // Client side: init arms 0 hooks; cost modifier alone does not arm treeUi/TreeConnected; shadow nodes arm both.
    fake_side = KILN_SIDE_CLIENT;
    CHECK(init(&api, 1));
    CHECK(level() == 2);
    CHECK(sub_count() == 0);
    CHECK(t_cost_client(0.5f, 0) == KILN_OK);
    CHECK(sub_count() == 8);
    CHECK(!has_ui_sub());
    set_tree({sn});
    CHECK(sub_count() == 10);
    CHECK(has_ui_sub() && bridges_enabled());
    set_tree({});
    CHECK(sub_count() == 8);
    CHECK(!has_ui_sub() && !bridges_enabled());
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

void active_to_idle_clears_stale_owners_and_marks_scan_stale() {
    use_side(KILN_SIDE_SERVER);
    CHECK(t_cost_wait(0) == KILN_OK);
    CHECK(init(&api, 1));
    CHECK(!g_shadow_active.server() && !g_shadow_active.client());

    // Activate via shadow nodes and populate server + client owner mappings.
    ShadowNode sn{};
    sn.id = 0x9002u;
    sn.cost = 1;
    sn.max_level = 1;
    set_tree({sn});
    CHECK(g_shadow_active.server() && g_shadow_active.client());
    Player p;
    {
        std::lock_guard lock(g_mu);
        g_server_addrs = {{reinterpret_cast<uintptr_t>(p.ui), key_of(KILN_WORLD_SERVER, kPlayer)}};
        g_client_addrs = {{reinterpret_cast<uintptr_t>(p.list), key_of(KILN_WORLD_CLIENT, kOther)}};
        g_client_key.store(key_of(KILN_WORLD_CLIENT, kOther), std::memory_order_release);
        publish_owners_locked();
    }
    g_server_scan_stale.store(false, std::memory_order_release);
    CHECK(owner_of(p.ui) == key_of(KILN_WORLD_SERVER, kPlayer));
    CHECK(owner_of(p.list) == key_of(KILN_WORLD_CLIENT, kOther));

    // Removing the last shadow node transitions active -> idle and drops stale owner entries immediately.
    set_tree({});
    CHECK(!g_shadow_active.server() && !g_shadow_active.client());
    CHECK(owner_of(p.ui) == 0 && owner_of(p.list) == 0);
    CHECK(g_client_key.load(std::memory_order_acquire) == 0);
    CHECK(g_server_scan_stale.load(std::memory_order_acquire));
}

void concurrent_idle_during_pre_does_not_resurrect_owners() {
    // Server TOCTOU: active -> idle mid-pre_server() must not resurrect g_server_addrs or clear g_server_scan_stale.
    use_side(KILN_SIDE_SERVER);
    CHECK(t_cost_wait(0) == KILN_OK);
    CHECK(init(&api, 1));
    ShadowNode sn{};
    sn.id = 0x9003u;
    sn.cost = 1;
    sn.max_level = 1;
    set_tree({sn});
    CHECK(g_shadow_active.server() && g_shadow_active.client());

    static Player srv_player;
    static bool srv_drop_once = false;
    srv_drop_once = true;
    KilnWorldApi fake_w{};
    fake_w.header = {sizeof fake_w, KILN_WORLD_VERSION};
    fake_w.find = +[](uint32_t, KilnEntity* out, uint32_t cap, uint32_t* n) -> KilnResult {
        if (cap && out) out[0] = kPlayer;
        if (n) *n = 1;
        return KILN_OK;
    };
    fake_w.component = +[](KilnEntity e, uint32_t hash, uint32_t* sz) -> const void* {
        if (e != kPlayer) return nullptr;
        if (srv_drop_once) {
            srv_drop_once = false;
            set_tree({});  // simulate concurrent active -> idle before pre_server() locks g_mu
        }
        if (hash == H_UI) {
            if (sz) *sz = sizeof srv_player.ui;
            return srv_player.ui;
        }
        if (hash == H_UNLOCKED) {
            if (sz) *sz = sizeof srv_player.list;
            return srv_player.list;
        }
        return nullptr;
    };
    const KilnWorldApi* prev_w = W;
    W = &fake_w;
    g_server_scan_stale.store(true, std::memory_order_release);
    pre_server();
    W = prev_w;
    CHECK(!g_shadow_active.server());
    CHECK(owner_of(srv_player.ui) == 0 && owner_of(srv_player.list) == 0);
    CHECK(g_server_scan_stale.load(std::memory_order_acquire));

    // Client TOCTOU: active -> idle mid-pre_client() must not resurrect g_client_key or g_client_addrs.
    use_side(KILN_SIDE_CLIENT);
    CHECK(init(&api, 1));
    set_tree({sn});
    CHECK(g_shadow_active.client());

    static uint8_t fake_play[256]{};
    static bool cli_drop_once = false;
    cli_drop_once = true;
    CHECK(L_masks == 0x80);
    KilnClientApi fake_c{};
    fake_c.header = {sizeof fake_c, KILN_CLIENT_VERSION};
    fake_c.state = +[](KilnClientState* out) -> KilnResult {
        out->session = KILN_SESSION_REMOTE;
        out->local_player = kOther;
        return KILN_OK;
    };
    const auto prev_world_fn = api.world;
    const auto prev_singleton_fn = api.singleton;
    const KilnClientApi* prev_c = C;
    api.world = +[](uint32_t kind) -> uintptr_t { return kind == KILN_WORLD_CLIENT ? uintptr_t{0x1234} : 0; };
    api.singleton = +[](uintptr_t, KilnStr) -> uintptr_t {
        if (cli_drop_once) {
            cli_drop_once = false;
            set_tree({});  // simulate concurrent active -> idle before pre_client() locks g_mu
        }
        return reinterpret_cast<uintptr_t>(fake_play);
    };
    C = &fake_c;
    pre_client();
    C = prev_c;
    api.world = prev_world_fn;
    api.singleton = prev_singleton_fn;
    CHECK(!g_shadow_active.client());
    CHECK(g_client_key.load(std::memory_order_acquire) == 0);
    CHECK(owner_of(fake_play + L_masks) == 0);
}

// ---- kiln#323: bidirectional shadow <-> native bridges, TreeConnected hook, login wait and fallback ----
namespace bridge_fixture {
constexpr uint32_t kRootId = 0x5000u;
constexpr uint32_t kGuardian = 0x5001u;
constexpr uint32_t kEvasion = 0x5002u;
constexpr uint32_t kAfterEvasion = 0x5003u;
constexpr uint32_t kSbStart = 0x6001u;
constexpr uint32_t kSpellblade = 0x6002u;
constexpr uint32_t kShadowOrphan = 0x6003u;
constexpr uint32_t kShadowOnGuardian = 0x6004u;
constexpr uint32_t kShadowToRoot = 0x6005u;
constexpr uint32_t kMultiNative = 0x5004u;

int idx(uint32_t id) {
    switch (id) {
        case kRootId: return 0;
        case kGuardian: return 1;
        case kEvasion: return 2;
        case kAfterEvasion: return 3;
        case kMultiNative: return 4;
        default: return -1;
    }
}

std::vector<RepairNode> native_nodes() {
    RepairNode r{kRootId, kRoot, 0, 0, {kGuardian}};
    RepairNode g{kGuardian, kPassive, 0, 1, {kRootId, kEvasion}};
    RepairNode e{kEvasion, kPassive, 0, 2, {kGuardian, kAfterEvasion}};
    RepairNode a{kAfterEvasion, kPassive, 0, 3, {kEvasion}};
    RepairNode m{kMultiNative, kPassive, 2, 4, {kGuardian}};
    return {r, g, e, a, m};
}

std::vector<ShadowNode> shadow_nodes(bool include_extra = false) {
    ShadowNode sb{};
    sb.id = kSbStart;
    sb.cost = 1;
    sb.max_level = 0;
    sb.index = 5;
    sb.from = {{kRootId, true}};
    sb.to = {kSpellblade};

    ShadowNode sp{};
    sp.id = kSpellblade;
    sp.cost = 2;
    sp.max_level = 0;
    sp.index = 6;
    sp.from = {{kSbStart, false}};
    sp.to = {kEvasion, kMultiNative};

    std::vector<ShadowNode> out = {sb, sp};
    if (include_extra) {
        ShadowNode orph{};
        orph.id = kShadowOrphan;
        orph.cost = 1;
        orph.index = 7;
        out.push_back(orph);

        ShadowNode on_g{};
        on_g.id = kShadowOnGuardian;
        on_g.cost = 1;
        on_g.index = 8;
        on_g.from = {{kGuardian, false}};
        out.push_back(on_g);

        ShadowNode to_root{};
        to_root.id = kShadowToRoot;
        to_root.cost = 1;
        to_root.index = 9;
        to_root.to = {kRootId};  // LinkDef {"from": "shadow", "to": "root"}
        out.push_back(to_root);
    }
    return out;
}

struct BridgePlayer {
    alignas(8) uint8_t list[0x904] = {};
    alignas(8) uint8_t ui[136] = {};
    void clear() {
        std::memset(list, 0, sizeof list);
        std::memset(ui, 0, sizeof ui);
    }
    void set_native(uint32_t id, bool on) {
        int slot = -1, free = -1;
        for (int i = 0; i < 256; ++i) {
            uint32_t v = 0;
            std::memcpy(&v, list + 4 + i * 4, 4);
            if (v == id) slot = i;
            if (!v && free < 0) free = i;
        }
        if (on) {
            if (slot < 0 && free >= 0) {
                std::memcpy(list + 4 + free * 4, &id, 4);
                list[0x804 + free] = 0x20;
            }
        } else if (slot >= 0) {
            std::memset(list + 4 + slot * 4, 0, 4);
            list[0x804 + slot] = 0;
        }
        rebuild();
    }
    void rebuild() {
        std::memset(ui, 0, sizeof ui);
        for (int i = 0; i < 256; ++i) {
            uint32_t id = 0;
            std::memcpy(&id, list + 4 + i * 4, 4);
            const int at = idx(id);
            if (at <= 0) continue;  // roots never set a mask bit
            const uint8_t lv = list[0x804 + i];
            if (id == kMultiNative) {
                if (lv < 0x20) continue;
                ui[0x20 + 0] = lv;
            }
            ui[at / 8] |= static_cast<uint8_t>(1u << (at % 8));
        }
    }
    void read_arrays(uint32_t ids[256], uint8_t lv[256]) const {
        std::memcpy(ids, list + 4, 256 * sizeof(uint32_t));
        std::memcpy(lv, list + 0x804, 256);
    }
};

bool native_is(uint32_t id, const uint8_t* masks, void*) {
    const int at = idx(id);
    return at >= 0 && ((masks[at / 8] >> (at % 8)) & 1) != 0;
}

bool native_set(uint32_t id, uint8_t* list, bool unlock, void*) {
    if (idx(id) <= 0) return false;
    int slot = -1, free = -1;
    for (int i = 0; i < 256; ++i) {
        uint32_t v = 0;
        std::memcpy(&v, list + 4 + i * 4, 4);
        if (v == id) slot = i;
        if (!v && free < 0) free = i;
    }
    if (unlock) {
        if (id == kMultiNative) {
            if (slot >= 0) {
                const uint8_t cur = list[0x804 + slot] >> 5;
                if (cur >= 2) return false;
                list[0x804 + slot] = static_cast<uint8_t>((cur + 1) << 5);
                return true;
            }
            if (free < 0) return false;
            std::memcpy(list + 4 + free * 4, &id, 4);
            list[0x804 + free] = 0x20;
            return true;
        }
        if (slot >= 0 || free < 0) return false;
        std::memcpy(list + 4 + free * 4, &id, 4);
        list[0x804 + free] = 0x20;
        return true;
    }
    if (slot < 0) return false;
    if (id == kMultiNative) {
        const uint8_t cur = list[0x804 + slot] >> 5;
        if (cur == 0) return false;
        list[0x804 + slot] = static_cast<uint8_t>((cur - 1) << 5);
        return true;
    }
    std::memset(list + 4 + slot * 4, 0, 4);
    list[0x804 + slot] = 0;
    return true;
}

// Native-only Reachable matching the game's walker (never walks shadow link lists).
bool native_reach(uint32_t id, const uint8_t* masks, void*) {
    if (native_is(id, masks, nullptr)) {
        if (id == kMultiNative) return (masks[0x20 + 0] >> 5) < 2;
        return false;
    }
    const auto g = repair::make_graph(native_nodes());
    auto it = g.at.find(id);
    if (it == g.at.end() || g.nodes[it->second].type == kRoot) return false;
    for (uint32_t nb : g.nodes[it->second].links) {
        auto nit = g.at.find(nb);
        if (nit == g.at.end()) continue;
        if (g.nodes[nit->second].type == kRoot || native_is(nb, masks, nullptr)) return true;
    }
    return false;
}

// Native-only TreeConnected matching the game's walker.
bool native_connected(const uint8_t* masks, void*) {
    uint64_t m[4] = {};
    std::memcpy(m, masks, sizeof m);
    const auto g = repair::make_graph(native_nodes());
    return repair::masks_connected(g, nullptr, false, m, [](uint32_t) { return false; }, false);
}

bool native_info(uint32_t id, void*, NativeNode* out) {
    if (idx(id) <= 0) return false;
    out->cost = id == kEvasion ? 4 : 2;
    out->max = id == kMultiNative ? 2 : 0;
    out->level_index = 0;
    return true;
}

struct ScopedOverrides {
    ScopedOverrides() {
        is_override = &native_is;
        set_override = &native_set;
        reach_override = &native_reach;
        connected_override = &native_connected;
        native_node_override = &native_info;
    }
    ~ScopedOverrides() {
        is_override = nullptr;
        set_override = nullptr;
        reach_override = nullptr;
        connected_override = nullptr;
        native_node_override = nullptr;
    }
};

void map_player(BridgePlayer& p, KilnEntity e, bool recorded = true) {
    {
        std::lock_guard lock(g_mu);
        g_server_addrs = {
            {reinterpret_cast<uintptr_t>(p.ui), key_of(KILN_WORLD_SERVER, e)},
            {reinterpret_cast<uintptr_t>(p.list), key_of(KILN_WORLD_SERVER, e)},
        };
        publish_owners_locked();
    }
    std::lock_guard wlock(g_wait_mu);
    g_recorded.clear();
    if (recorded) g_recorded.insert(key_of(KILN_WORLD_SERVER, e));
}
}  // namespace bridge_fixture

void kiln323_bidirectional_bridge_unlock_and_unlearn() {
    using namespace bridge_fixture;
    ScopedOverrides ov;
    use_side(KILN_SIDE_SERVER);
    CHECK(init(&api, 1));
    set_tree(shadow_nodes(true), native_nodes());
    CHECK(bridges_enabled() && !shadow_to_native_blocked());

    BridgePlayer p;
    map_player(p, kPlayer);
    CHECK(t_set(KILN_WORLD_SERVER, kPlayer, nullptr, 0) == KILN_OK);

    // 1. Learn sb_start -> spellblade -> unlock EvasionAttack (with discount check too).
    CHECK(hk_reach(kSbStart, p.ui, TREE));
    CHECK(!hk_reach(kSpellblade, p.ui, TREE));
    CHECK(!hk_reach(kEvasion, p.ui, TREE));
    CHECK(hk_set(kSbStart, p.list, true, TREE));
    CHECK(hk_reach(kSpellblade, p.ui, TREE));
    CHECK(!hk_reach(kEvasion, p.ui, TREE));  // spellblade not learned yet
    CHECK(hk_set(kSpellblade, p.list, true, TREE));
    CHECK(hk_reach(kEvasion, p.ui, TREE));   // kiln#323: bridge opens EvasionAttack!

    // Discounted unlock through a shadow bridge still notes and records the discount.
    CHECK(t_cost_set(KILN_WORLD_SERVER, kPlayer, 0.5f) == KILN_OK);
    CHECK(hk_reach(kEvasion, p.ui, TREE));
    CHECK(hk_set(kEvasion, p.list, true, TREE));
    p.rebuild();
    CHECK(rows(kPlayer) == (std::vector<std::pair<uint32_t, uint16_t>>{{kEvasion, 2}}));
    CHECK(t_cost_forget(KILN_WORLD_SERVER, kPlayer) == KILN_OK);

    // Once EvasionAttack is already unlocked, Reachable returns false (never re-offers Unlock).
    CHECK(!hk_reach(kEvasion, p.ui, TREE));

    // Unwinding Reachable call never overrides result to true on a shadow bridge.
    {
        KilnCallFrame f{};
        f.gpr[0] = kMultiNative;
        f.gpr[1] = reinterpret_cast<uintptr_t>(p.ui);
        f.gpr[2] = reinterpret_cast<uintptr_t>(TREE);
        f.rax = 0;
        KilnGameFuncCall c{};
        c.size = sizeof c;
        c.func_id = gf::skills::reachable::kStableId;
        c.flags = KILN_GF_CALL_UNWINDING;
        c.frame = &f;
        gf::skills::reachable::AfterEvent ev(&c);
        on_reach_after(ev);
        CHECK(!ev.result());
    }

    // Multi-level native node bridged from shadow: locked -> reachable, level 1 < max -> reachable, maxed -> false.
    CHECK(hk_reach(kMultiNative, p.ui, TREE));
    CHECK(hk_set(kMultiNative, p.list, true, TREE));
    p.rebuild();
    CHECK(hk_reach(kMultiNative, p.ui, TREE));  // level 1 of 2
    CHECK(hk_set(kMultiNative, p.list, true, TREE));
    p.rebuild();
    CHECK(!hk_reach(kMultiNative, p.ui, TREE));  // maxed at 2 of 2
    CHECK(hk_set(kMultiNative, p.list, false, TREE));
    CHECK(hk_set(kMultiNative, p.list, false, TREE));
    p.rebuild();
    CHECK(hk_reach(kMultiNative, p.ui, TREE));  // back to level 0 -> reachable again via spellblade

    // Shadow node linked to a native root via `to` (e.g., LinkDef {"from": "shadow", "to": "root"}): reachable!
    CHECK(hk_reach(kShadowToRoot, p.ui, TREE));
    CHECK(hk_set(kShadowToRoot, p.list, true, TREE));
    CHECK(hk_connected(p.ui, TREE));
    CHECK(hk_set(kShadowToRoot, p.list, false, TREE));

    // Unlock AfterEvasion natively from EvasionAttack, plus Guardian from Root.
    CHECK(hk_reach(kAfterEvasion, p.ui, TREE));
    CHECK(hk_set(kAfterEvasion, p.list, true, TREE));
    CHECK(hk_set(kGuardian, p.list, true, TREE));
    p.rebuild();
    CHECK(hk_connected(p.ui, TREE));

    // 2. Unlearning Guardian succeeds while EvasionAttack + AfterEvasion stay anchored via spellblade.
    CHECK(hk_set(kGuardian, p.list, false, TREE));
    p.rebuild();
    CHECK(hk_connected(p.ui, TREE));

    // 3. Refusing to unlearn spellblade / sb_start while EvasionAttack has no alternate native path.
    CHECK(!hk_set(kSpellblade, p.list, false, TREE));
    CHECK(!hk_set(kSbStart, p.list, false, TREE));
    int32_t linked = -1;
    CHECK(t_linked(KILN_WORLD_SERVER, kPlayer, p.ui, TREE, kSpellblade, &linked) == KILN_OK && linked == 0);
    CHECK(t_linked(KILN_WORLD_SERVER, kPlayer, p.ui, TREE, kSbStart, &linked) == KILN_OK && linked == 0);

    // Even if NodeSet bypassed list reading (e.g. reflection missing), TreeConnected refuses removing spellblade.
    const KilnSkillsShadowEntry only_start[] = {{kSbStart, 1, {}}};
    CHECK(t_set(KILN_WORLD_SERVER, kPlayer, only_start, 1) == KILN_OK);
    CHECK(!hk_connected(p.ui, TREE));
    const KilnSkillsShadowEntry both_sb[] = {{kSbStart, 1, {}}, {kSpellblade, 1, {}}};
    CHECK(t_set(KILN_WORLD_SERVER, kPlayer, both_sb, 2) == KILN_OK);
    CHECK(hk_connected(p.ui, TREE));

    // Scratch ui (unowned, e.g. GameTree.Simulate) stays native-only.
    alignas(8) uint8_t scratch_ui[136];
    std::memcpy(scratch_ui, p.ui, sizeof scratch_ui);
    CHECK(!hk_connected(scratch_ui, TREE));

    // 4. Once Guardian (alternate native path) IS learned, unlearning spellblade and sb_start succeeds.
    CHECK(hk_set(kGuardian, p.list, true, TREE));
    p.rebuild();
    CHECK(t_linked(KILN_WORLD_SERVER, kPlayer, p.ui, TREE, kSpellblade, &linked) == KILN_OK && linked == 1);
    CHECK(hk_set(kSpellblade, p.list, false, TREE));
    CHECK(hk_set(kSbStart, p.list, false, TREE));
    uint32_t lv = 99;
    CHECK(t_level(KILN_WORLD_SERVER, kPlayer, kSpellblade, &lv, nullptr) == KILN_OK && lv == 0);
    CHECK(t_level(KILN_WORLD_SERVER, kPlayer, kSbStart, &lv, nullptr) == KILN_OK && lv == 0);
    CHECK(hk_connected(p.ui, TREE));

    // 5. Native anchor of a shadow node cannot be unlearned while the shadow node hangs solely on it.
    CHECK(hk_reach(kShadowOnGuardian, p.ui, TREE));
    CHECK(hk_set(kShadowOnGuardian, p.list, true, TREE));
    CHECK(hk_connected(p.ui, TREE));
    p.set_native(kGuardian, false);
    CHECK(!hk_connected(p.ui, TREE));  // EvasionAttack + kShadowOnGuardian both disconnected!
    p.set_native(kGuardian, true);
    CHECK(hk_connected(p.ui, TREE));

    CHECK(t_set(KILN_WORLD_SERVER, kPlayer, nullptr, 0) == KILN_OK);
    set_tree({}, {});
}

void kiln323_login_check_native_only_and_wait() {
    using namespace bridge_fixture;
    ScopedOverrides ov;
    use_side(KILN_SIDE_SERVER);
    CHECK(init(&api, 1));
    set_tree(shadow_nodes(true), native_nodes());

    BridgePlayer p;
    map_player(p, kPlayer, /*recorded=*/true);
    p.set_native(kEvasion, true);
    uint32_t ids[256];
    uint8_t lv[256];
    p.read_arrays(ids, lv);

    // 1. Inside LoginCheck (t_native_only == true), an orphaned shadow entry never causes TreeConnected to fail.
    const KilnSkillsShadowEntry with_orphan[] = {{kSbStart, 1, {}}, {kSpellblade, 1, {}}, {kShadowOrphan, 1, {}}};
    CHECK(t_set(KILN_WORLD_SERVER, kPlayer, with_orphan, 3) == KILN_OK);
    native_costs_only(true);
    CHECK(hk_connected(p.ui, TREE));
    native_costs_only(false);
    CHECK(!hk_connected(p.ui, TREE));  // outside LoginCheck (unlearn), orphaned shadow node is flagged

    // Unrooted spellblade (missing sb_start) cannot bridge EvasionAttack even inside LoginCheck.
    const KilnSkillsShadowEntry unrooted[] = {{kSpellblade, 1, {}}};
    CHECK(t_set(KILN_WORLD_SERVER, kPlayer, unrooted, 1) == KILN_OK);
    native_costs_only(true);
    CHECK(!hk_connected(p.ui, TREE));
    native_costs_only(false);

    // 2. shadow_login_waits holds a joined player until carried gameShadow loads, then stops immediately.
    CHECK(t_set(KILN_WORLD_SERVER, kPlayer, nullptr, 0) == KILN_OK);
    g_fake_tick_ms = 1000;
    CHECK(shadow_login_waits(p.list, ids, lv, 256));
    g_fake_tick_ms = 3000;
    CHECK(shadow_login_waits(p.list, ids, lv, 256));
    const KilnSkillsShadowEntry loaded[] = {{kSbStart, 1, {}}, {kSpellblade, 1, {}}};
    CHECK(t_set(KILN_WORLD_SERVER, kPlayer, loaded, 2) == KILN_OK);
    CHECK(!shadow_login_waits(p.list, ids, lv, 256));
    repair::Plan plan;
    CHECK(repair_plan_for(p.list, ids, lv, 256, &plan) && plan.empty());

    // 3. Timeout: if carried gameShadow never brings the bridge, waits kShadowWaitMs then repairs cleanly.
    CHECK(t_set(KILN_WORLD_SERVER, kPlayer, nullptr, 0) == KILN_OK);
    g_fake_tick_ms = 10000;
    CHECK(shadow_login_waits(p.list, ids, lv, 256));
    g_fake_tick_ms = 14999;
    CHECK(shadow_login_waits(p.list, ids, lv, 256));
    g_fake_tick_ms = 15000;
    CHECK(!shadow_login_waits(p.list, ids, lv, 256));  // timed out -> kGaveUp
    g_fake_tick_ms = 15100;
    CHECK(!shadow_login_waits(p.list, ids, lv, 256));  // stays given up for same player
    CHECK(repair_plan_for(p.list, ids, lv, 256, &plan) && plan.strip.size() == 1);

    // Chunk-slot reuse by another entity gets a fresh wait (never inherits kPlayer's kGaveUp).
    map_player(p, kOther, /*recorded=*/true);
    g_fake_tick_ms = 20000;
    CHECK(shadow_login_waits(p.list, ids, lv, 256));

    // Same entity ID leaving and rejoining clears stale kGaveUp when pre_server drops absent players.
    map_player(p, kPlayer, /*recorded=*/true);
    g_fake_tick_ms = 25000;
    CHECK(shadow_login_waits(p.list, ids, lv, 256));
    g_fake_tick_ms = 30000;
    CHECK(!shadow_login_waits(p.list, ids, lv, 256));  // kGaveUp for kPlayer
    {
        std::lock_guard wlock(g_wait_mu);
        g_recorded.clear();  // kPlayer left
        std::erase_if(g_shadow_waiting, [&](const auto& kv) { return kv.second.key != 0 && !g_recorded.count(kv.second.key); });
    }
    map_player(p, kPlayer, /*recorded=*/true);  // kPlayer rejoins on same entity ID + component address
    g_fake_tick_ms = 31000;
    CHECK(shadow_login_waits(p.list, ids, lv, 256));

    // Unmapped pre-33.4 save holding shadow nodes + bridged native node MUST wait while key == 0 (else migrate() fails!),
    // then stop waiting immediately once pre_server maps the component to a player key.
    {
        BridgePlayer pre334;
        pre334.set_native(kEvasion, true);
        // Write shadow ids directly into raw save slots (as a pre-33.4 save holds them)
        std::memcpy(pre334.list + 4 + 1 * 4, &kSbStart, 4);
        pre334.list[0x804 + 1] = 0x20;
        std::memcpy(pre334.list + 4 + 2 * 4, &kSpellblade, 4);
        pre334.list[0x804 + 2] = 0x20;
        uint32_t p334_ids[256];
        uint8_t p334_lv[256];
        pre334.read_arrays(p334_ids, p334_lv);
        g_fake_tick_ms = 40000;
        CHECK(shadow_login_waits(pre334.list, p334_ids, p334_lv, 256));  // unmapped -> wait for pre_server!
        map_player(pre334, kOther, /*recorded=*/true);
        g_fake_tick_ms = 40050;
        CHECK(!shadow_login_waits(pre334.list, p334_ids, p334_lv, 256));  // mapped -> migrating shadow nodes suffice!

        // Unmapped kGaveUp timeout stays given up on consecutive ticks, but expires after > kUnmappedMs idle so a
        // later entity reusing the same ECS slot before pre_server maps it gets a fresh wait.
        BridgePlayer reuse;
        reuse.set_native(kEvasion, true);
        uint32_t r_ids[256];
        uint8_t r_lv[256];
        reuse.read_arrays(r_ids, r_lv);
        g_fake_tick_ms = 50000;
        CHECK(shadow_login_waits(reuse.list, r_ids, r_lv, 256));
        g_fake_tick_ms = 51000;
        CHECK(!shadow_login_waits(reuse.list, r_ids, r_lv, 256));  // unmapped kGaveUp
        g_fake_tick_ms = 51050;
        CHECK(!shadow_login_waits(reuse.list, r_ids, r_lv, 256));  // consecutive tick stays given up
        g_fake_tick_ms = 53000;                                    // > kUnmappedMs gap: new entity at reused slot!
        CHECK(shadow_login_waits(reuse.list, r_ids, r_lv, 256));

        // Abandoned mid-wait unmapped entry (key == 0, since != kGaveUp) expires after > kUnmappedMs idle so a later
        // unmapped entity OR newly mapped entity reusing the slot gets a fresh wait instead of an immediate timeout.
        g_fake_tick_ms = 55000;                                    // > kUnmappedMs idle since 53000
        CHECK(shadow_login_waits(reuse.list, r_ids, r_lv, 256));   // fresh unmapped wait (not immediate kGaveUp!)
        g_fake_tick_ms = 55999;
        CHECK(shadow_login_waits(reuse.list, r_ids, r_lv, 256));
        g_fake_tick_ms = 58000;                                    // > kUnmappedMs idle since 55999 -> fresh unmapped wait
        CHECK(shadow_login_waits(reuse.list, r_ids, r_lv, 256));
        map_player(reuse, kOther, /*recorded=*/true);
        g_fake_tick_ms = 60000;                                    // > kUnmappedMs idle since 58000 -> fresh mapped wait!
        CHECK(shadow_login_waits(reuse.list, r_ids, r_lv, 256));
        g_fake_tick_ms = 64999;
        CHECK(shadow_login_waits(reuse.list, r_ids, r_lv, 256));
        g_fake_tick_ms = 65000;
        CHECK(!shadow_login_waits(reuse.list, r_ids, r_lv, 256));  // mapped kOther times out after full kShadowWaitMs

        // Mapped kGaveUp slot reused by a freshly spawned unmapped entity (key == 0) also starts fresh.
        {
            std::lock_guard lock(g_mu);
            g_server_addrs.clear();
            publish_owners_locked();  // reuse.list is now unmapped (key == 0)
        }
        g_fake_tick_ms = 65050;
        CHECK(shadow_login_waits(reuse.list, r_ids, r_lv, 256));  // fresh unmapped wait

        // Reused slot arriving with !needs_wait must NOT attribute an earlier entity's abandoned wait, and
        // non-monotonic timestamps clamp elapsed wait time to 0 ms instead of underflowing.
        std::vector<std::string> logs;
        g_capture_logs = &logs;
        reuse.set_native(kGuardian, true);  // now natively connected -> !needs_wait
        reuse.read_arrays(r_ids, r_lv);
        map_player(reuse, kOther, /*recorded=*/true);
        g_fake_tick_ms = 67000;  // > kUnmappedMs after 65050 -> stale unmapped entry must not log for kOther
        CHECK(!shadow_login_waits(reuse.list, r_ids, r_lv, 256));
        CHECK(logs.empty());

        // Different mapped entity's abandoned wait at the same slot must not log for kPlayer.
        reuse.set_native(kGuardian, false);
        reuse.read_arrays(r_ids, r_lv);
        g_fake_tick_ms = 68000;
        CHECK(shadow_login_waits(reuse.list, r_ids, r_lv, 256));  // kOther starts waiting
        reuse.set_native(kGuardian, true);
        reuse.read_arrays(r_ids, r_lv);
        map_player(reuse, kPlayer, /*recorded=*/true);
        g_fake_tick_ms = 68100;
        CHECK(!shadow_login_waits(reuse.list, r_ids, r_lv, 256));
        CHECK(logs.empty());

        // Same entity with non-monotonic clock jump (now < since) clamps waited time to 0 ms.
        reuse.set_native(kGuardian, false);
        reuse.read_arrays(r_ids, r_lv);
        g_fake_tick_ms = 70000;
        CHECK(shadow_login_waits(reuse.list, r_ids, r_lv, 256));
        reuse.set_native(kGuardian, true);
        reuse.read_arrays(r_ids, r_lv);
        g_fake_tick_ms = 69900;  // clock moved backwards
        CHECK(!shadow_login_waits(reuse.list, r_ids, r_lv, 256));
        CHECK(logs.size() == 1 && logs[0].find("waited 0 ms") != std::string::npos);
        g_capture_logs = nullptr;

        map_player(p, kPlayer, /*recorded=*/true);
    }

    // 4. Zero-wait cases: unrecorded lab entity, already-connected vanilla save, and mod removed.
    map_player(p, kPlayer, /*recorded=*/false);
    CHECK(!shadow_login_waits(p.list, ids, lv, 256));
    map_player(p, kPlayer, /*recorded=*/true);
    p.set_native(kGuardian, true);
    p.read_arrays(ids, lv);
    CHECK(!shadow_login_waits(p.list, ids, lv, 256));  // already natively connected -> 0 ms wait
    p.set_native(kGuardian, false);
    p.read_arrays(ids, lv);
    set_tree({}, native_nodes());                       // mod removed -> 0 ms wait + EvasionAttack repaired out
    CHECK(!shadow_login_waits(p.list, ids, lv, 256));
    CHECK(repair_plan_for(p.list, ids, lv, 256, &plan) && plan.strip.size() == 1);

    g_fake_tick_ms = 0;
    set_tree({}, {});
}

void kiln323_fallback_when_tree_connected_unavailable() {
    using namespace bridge_fixture;
    ScopedOverrides ov;
    use_side(KILN_SIDE_SERVER);
    BridgePlayer p;

    // A. skills/TreeConnected unresolved: shadow table stays on, bridges stay one-way (native -> shadow only).
    const auto prev_state = gf_api.state;
    gf_api.state = +[](uint32_t id) -> uint32_t {
        return id == gf::skills::treeConnected::kStableId ? KILN_GF_STATE_UNRESOLVED : KILN_GF_STATE_RESOLVED;
    };
    CHECK(init(&api, 1));
    CHECK(level() == 1);
    set_tree(shadow_nodes(false), native_nodes());
    CHECK(lazy_sub_count() == 8);
    CHECK(!bridges_enabled() && shadow_to_native_blocked());
    map_player(p, kPlayer);
    const KilnSkillsShadowEntry learned_sb[] = {{kSbStart, 1, {}}, {kSpellblade, 1, {}}};
    CHECK(t_set(KILN_WORLD_SERVER, kPlayer, learned_sb, 2) == KILN_OK);
    CHECK(!hk_reach(kEvasion, p.ui, TREE));  // shadow -> native blocked!
    // In fallback mode too, unlearning sb_start is refused while EvasionAttack is LOCKED (would strand spellblade).
    CHECK(!hk_set(kSbStart, p.list, false, TREE));
    // Remote-client bridge override: joined client follows the server's bridge state regardless of local TreeConnected.
    int32_t active = -1;
    CHECK(t_bridge_state(-1, &active) == KILN_OK && active == 0);
    CHECK(t_bridge_state(1, &active) == KILN_OK && active == 0);
    CHECK(!shadow_to_native_blocked());  // remote server has bridges on -> client page unblocked!
    CHECK(t_bridge_state(2, nullptr) == KILN_OK);
    CHECK(shadow_to_native_blocked());   // cleared -> back to local state (off)
    CHECK(t_bridge_state(3, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    // Native -> shadow (#286) still works cleanly!
    CHECK(t_set(KILN_WORLD_SERVER, kPlayer, nullptr, 0) == KILN_OK);
    p.set_native(kGuardian, true);
    p.set_native(kEvasion, true);
    CHECK(hk_reach(kSpellblade, p.ui, TREE));
    gf_api.state = prev_state;
    set_tree({}, {});

    // B. skills/TreeConnected fails to install: shadow table stays on, bridges stay one-way.
    gf_fail_func = gf::skills::treeConnected::kStableId;
    CHECK(init(&api, 1));
    set_tree(shadow_nodes(false), native_nodes());
    CHECK(level() == 1 && lazy_sub_count() == 8);
    CHECK(!bridges_enabled() && shadow_to_native_blocked());
    p.clear();
    map_player(p, kPlayer);
    CHECK(t_set(KILN_WORLD_SERVER, kPlayer, learned_sb, 2) == KILN_OK);
    CHECK(!hk_reach(kEvasion, p.ui, TREE));
    gf_fail_func = 0;
    set_tree({}, {});

    // C. skills/TreeConnected faults at runtime: shadow table stays on, bridges degrade cleanly to one-way.
    CHECK(init(&api, 1));
    set_tree(shadow_nodes(false), native_nodes());
    CHECK(level() == 1 && lazy_sub_count() == 9 && bridges_enabled() && !shadow_to_native_blocked());
    // Remote-client bridge override on a client whose local TreeConnected IS active: server off blocks client page!
    int32_t active_c = -1;
    CHECK(t_bridge_state(-1, &active_c) == KILN_OK && active_c == 1);
    CHECK(t_bridge_state(0, &active_c) == KILN_OK && active_c == 1);
    CHECK(shadow_to_native_blocked());  // remote server off -> client page blocked!
    client_world_stopping();
    CHECK(!shadow_to_native_blocked());  // client world stopped -> override cleared!
    map_player(p, kPlayer);
    CHECK(t_set(KILN_WORLD_SERVER, kPlayer, learned_sb, 2) == KILN_OK);
    CHECK(hk_reach(kEvasion, p.ui, TREE));
    fire_disabled(gf::skills::treeConnected::kStableId);
    CHECK(level() == 1);  // shadow table itself stays up!
    CHECK(!bridges_enabled() && shadow_to_native_blocked());
    CHECK(!hk_reach(kEvasion, p.ui, TREE));
    CHECK(t_set(KILN_WORLD_SERVER, kPlayer, nullptr, 0) == KILN_OK);
    set_tree({}, {});

    // D. Concurrent fault firing during TreeConnected subscription must never leave g_bridges_on true (Dekker guard).
    gf_fault_during_subscribe = gf::skills::treeConnected::kStableId;
    CHECK(init(&api, 1));
    set_tree(shadow_nodes(false), native_nodes());
    CHECK(level() == 1);
    CHECK(!bridges_enabled() && shadow_to_native_blocked());
    gf_fault_during_subscribe = 0;
    set_tree({}, {});
    CHECK(init(&api, 1));
}

// ---- kiln#355: a mod's own root (a section's start at the inner ring) ----
namespace mod_root_fixture {
using namespace bridge_fixture;
constexpr uint32_t kModRoot = 0x7001u;
constexpr uint32_t kSec1 = 0x7002u;
constexpr uint32_t kSec2 = 0x7003u;

// As tree.cpp builds them: root -> sec1 -> sec2, and root -> AfterEvasion (a game node: a bridge from the root)
std::vector<ShadowNode> nodes() {
    ShadowNode r{};
    r.id = kModRoot;
    r.cost = 0;
    r.index = 10;
    r.root = true;
    r.to = {kSec1, kAfterEvasion};

    ShadowNode s1{};
    s1.id = kSec1;
    s1.cost = 1;
    s1.index = 11;
    s1.from = {{kModRoot, true}};
    s1.to = {kSec2};

    ShadowNode s2{};
    s2.id = kSec2;
    s2.cost = 1;
    s2.index = 12;
    s2.from = {{kSec1, false}};
    return {r, s1, s2};
}
}  // namespace mod_root_fixture

void kiln355_a_mod_root_is_never_taken_and_starts_its_section() {
    using namespace mod_root_fixture;
    ScopedOverrides ov;
    use_side(KILN_SIDE_SERVER);
    CHECK(init(&api, 1));
    set_tree(nodes(), native_nodes());
    CHECK(bridges_enabled());

    BridgePlayer p;
    map_player(p, kPlayer);
    CHECK(t_set(KILN_WORLD_SERVER, kPlayer, nullptr, 0) == KILN_OK);

    // The root itself: never reachable, NodeSet refuses it, the table never holds it, a save's copy is dropped.
    CHECK(!hk_reach(kModRoot, p.ui, TREE));
    CHECK(!hk_set(kModRoot, p.list, true, TREE));
    const KilnSkillsShadowEntry forged[] = {{kModRoot, 1, {}}};
    CHECK(t_set(KILN_WORLD_SERVER, kPlayer, forged, 1) == KILN_OK);
    uint32_t lv = 99;
    CHECK(t_level(KILN_WORLD_SERVER, kPlayer, kModRoot, &lv, nullptr) == KILN_OK && lv == 0);
    CHECK(migrate(p.list, kModRoot, 0x20));        // taken out of the save list
    CHECK(migrate(nullptr, kModRoot, 0x20));       // even before the player is known (no warning)
    CHECK(t_level(KILN_WORLD_SERVER, kPlayer, kModRoot, &lv, nullptr) == KILN_OK && lv == 0);

    // Its section: the first node is open from the start, like a node next to a game root.
    CHECK(hk_reach(kSec1, p.ui, TREE));
    CHECK(!hk_reach(kSec2, p.ui, TREE));
    CHECK(hk_set(kSec1, p.list, true, TREE));
    CHECK(hk_reach(kSec2, p.ui, TREE));
    CHECK(hk_set(kSec2, p.list, true, TREE));
    CHECK(!hk_set(kSec1, p.list, false, TREE));  // sec2 hangs on it
    CHECK(hk_set(kSec2, p.list, false, TREE));
    CHECK(hk_set(kSec1, p.list, false, TREE));   // nothing hangs on it: the root needs no taken node
    CHECK(t_level(KILN_WORLD_SERVER, kPlayer, kSec1, &lv, nullptr) == KILN_OK && lv == 0);

    // A game node linked with the root is a bridge from a node every player has (bridges on).
    CHECK(hk_reach(kAfterEvasion, p.ui, TREE));
    CHECK(hk_set(kAfterEvasion, p.list, true, TREE));
    p.rebuild();
    CHECK(!hk_reach(kAfterEvasion, p.ui, TREE));  // taken: never offered again
    CHECK(hk_connected(p.ui, TREE));               // no shadow node taken: the root's bridge still holds it
    alignas(8) uint8_t scratch_ui[136];
    std::memcpy(scratch_ui, p.ui, sizeof scratch_ui);
    CHECK(!hk_connected(scratch_ui, TREE));        // a scratch copy (no player) stays the game's own check

    // Join: the save keeps AfterEvasion and nothing waits; with the mod gone the repair takes it out.
    uint32_t ids[256];
    uint8_t lvs[256];
    p.read_arrays(ids, lvs);
    repair::Plan plan;
    CHECK(repair_plan_for(p.list, ids, lvs, 256, &plan) && plan.strip.empty());
    CHECK(!shadow_login_waits(p.list, ids, lvs, 256));
    {
        // A save that holds the root's id (a node an older version of the mod let players take): the join neither waits on it nor
        // strips a game node for it; the guard's strip moves it out of the list (a shadow id) and migrate drops it (cost 0: nothing
        // was paid, and no level is kept anywhere)
        uint32_t sids[256];
        uint8_t slv[256];
        p.read_arrays(sids, slv);
        int free_slot = -1;
        for (int i = 0; i < 256 && free_slot < 0; ++i)
            if (!sids[i]) free_slot = i;
        CHECK(free_slot >= 0);
        sids[free_slot] = kModRoot;
        slv[free_slot] = 0x20;
        CHECK(!shadow_login_waits(p.list, sids, slv, 256));
        CHECK(repair_plan_for(p.list, sids, slv, 256, &plan) && plan.strip.empty());
        CHECK(is_shadow(kModRoot));
        CHECK(migrate(p.list, kModRoot, slv[free_slot]));
        CHECK(t_level(KILN_WORLD_SERVER, kPlayer, kModRoot, &lv, nullptr) == KILN_OK && lv == 0);
    }
    set_tree({}, native_nodes());
    CHECK(repair_plan_for(p.list, ids, lvs, 256, &plan) && plan.strip.size() == 1 && ids[plan.strip[0]] == kAfterEvasion);
    set_tree({}, {});

    // Bridges off (skills/TreeConnected fails to install): the section still opens; the root's bridge stays one-way.
    gf_fail_func = gf::skills::treeConnected::kStableId;
    CHECK(init(&api, 1));
    set_tree(nodes(), native_nodes());
    CHECK(!bridges_enabled());
    p.clear();
    map_player(p, kPlayer);
    CHECK(hk_reach(kSec1, p.ui, TREE));
    CHECK(!hk_reach(kAfterEvasion, p.ui, TREE));
    CHECK(!hk_reach(kModRoot, p.ui, TREE));
    gf_fail_func = 0;
    CHECK(t_set(KILN_WORLD_SERVER, kPlayer, nullptr, 0) == KILN_OK);
    set_tree({}, {});
    CHECK(init(&api, 1));
}

// ---- kiln#395: a game tree another mod made bigger than 256 nodes ----
// The game keeps a learned node as one of 256 mask bits by tree position. What the other mod does with its nodes past
// position 255 is its own: here it keeps them in a store of its own (`theirs`), its replaced functions know them, and Kiln can't
// see them (nor are they in UnlockedSkillNodes, unless a test puts them there).
namespace overflow_fixture {
constexpr uint32_t kBase = 310;
constexpr uint32_t id_at(uint32_t i) { return 0x30000u + i; }
constexpr uint32_t kRootNode = id_at(0), kNear = id_at(1), kFar = id_at(300), kHeld = id_at(5);  // root - near - FAR - held
constexpr uint32_t kFarLeaf = id_at(301);                                                      // near - FAR LEAF
constexpr uint32_t kGate = id_at(6), kBridged = id_at(7);                                      // root - gate - bridged
constexpr uint32_t kLeaf = id_at(8);                                                           // root - leaf
constexpr uint32_t kFarEnd = id_at(302), kFarTail = id_at(303);                                // gate - FAR END - FAR TAIL
constexpr uint32_t kStart = 0x40001u, kArm = 0x40002u, kHang = 0x40003u, kFarArm = 0x40004u;   // Kiln's shadow nodes

std::set<uint32_t> theirs;       // the other mod's own store
bool far_in_list = false;     // it also uses the game's list
int asked = 0;                // how often its connectivity check ran

std::vector<RepairNode> native_nodes(uint32_t count = kBase) {
    std::vector<RepairNode> v;
    for (uint32_t i = 0; i < count; ++i) v.push_back(RepairNode{id_at(i), static_cast<uint8_t>(i ? kPassive : kRoot), 0, i, {}});
    auto link = [&](uint32_t a, uint32_t b) {
        if (a - id_at(0) >= count || b - id_at(0) >= count) return;
        v[a - id_at(0)].links.push_back(b), v[b - id_at(0)].links.push_back(a);
    };
    link(kRootNode, kNear), link(kNear, kFar), link(kFar, kHeld), link(kNear, kFarLeaf), link(kRootNode, kGate);
    link(kGate, kBridged), link(kRootNode, kLeaf), link(kGate, kFarEnd), link(kFarEnd, kFarTail);
    return v;
}
// start (on the root) - arm - bridged and held (game nodes); near (or FAR) - hang; start - far arm - FAR TAIL
std::vector<ShadowNode> shadow_nodes(bool on_far = false) {
    ShadowNode s{}, a{}, h{}, f{};
    s.id = kStart, s.cost = 1, s.index = kBase, s.from = {{kRootNode, true}}, s.to = {kArm, kFarArm};
    a.id = kArm, a.cost = 1, a.index = kBase + 1, a.from = {{kStart, false}}, a.to = {kBridged, kHeld};
    h.id = kHang, h.cost = 1, h.index = kBase + 2, h.from = {{on_far ? kFar : kNear, false}};
    f.id = kFarArm, f.cost = 1, f.index = kBase + 3, f.from = {{kStart, false}}, f.to = {kFarTail};
    return {s, a, h, f};
}

int at(uint32_t id) { return id > kRootNode && id < id_at(kBase) ? static_cast<int>(id - kRootNode) : -1; }
bool is(uint32_t id, const uint8_t* masks, void*) {
    const int i = at(id);
    return i >= 256 ? theirs.count(id) > 0 : i >= 0 && ((masks[i / 8] >> (i % 8)) & 1) != 0;
}
bool set(uint32_t id, uint8_t* list, bool unlock, void*) {
    const int i = at(id);
    if (i < 0) return false;
    if (i >= 256) {
        if (unlock ? !theirs.insert(id).second : !theirs.erase(id)) return false;
        if (!far_in_list) return true;
    }
    int slot = -1, free = -1;
    for (int s = 0; s < 256; ++s) {
        uint32_t v = 0;
        std::memcpy(&v, list + 4 + s * 4, 4);
        if (v == id) slot = s;
        if (!v && free < 0) free = s;
    }
    if (unlock ? slot >= 0 || free < 0 : slot < 0) return false;
    const int s = unlock ? free : slot;
    const uint32_t v = unlock ? id : 0;
    std::memcpy(list + 4 + s * 4, &v, 4);
    list[0x804 + s] = unlock ? 0x20 : 0;
    return true;
}
// the other mod's connectivity check: game links only, and it knows its own nodes
bool connected(const uint8_t* masks, void*) {
    ++asked;
    const auto g = repair::make_graph(native_nodes());
    std::unordered_set<uint32_t> rn, rs;
    auto learned = [&](uint32_t id) { return is(id, masks, nullptr); };
    repair::walk_combined(g, nullptr, false, learned, [](uint32_t) { return false; }, rn, rs);
    for (uint32_t i = 1; i < kBase; ++i)
        if (learned(id_at(i)) && !rn.count(id_at(i))) return false;
    return true;
}
bool node_info(uint32_t id, void*, NativeNode* out) {
    if (at(id) < 0) return false;
    *out = NativeNode{1, 0, 0};
    return true;
}

struct Scope {
    Scope() {
        theirs.clear(), far_in_list = false, asked = 0;
        is_override = &is, set_override = &set, connected_override = &connected, native_node_override = &node_info;
        use_side(KILN_SIDE_SERVER);
        CHECK(init(&api, 1));
        set_tree(shadow_nodes(), native_nodes());
        CHECK(bridges_enabled());
        CHECK(t_set(KILN_WORLD_SERVER, kPlayer, nullptr, 0) == KILN_OK);
    }
    ~Scope() {
        t_set(KILN_WORLD_SERVER, kPlayer, nullptr, 0);
        set_tree({}, {});
        is_override = nullptr, set_override = nullptr, connected_override = nullptr, native_node_override = nullptr;
    }
};

struct Who {
    alignas(8) uint8_t list[0x904] = {};
    alignas(8) uint8_t ui[136] = {};
    uint32_t ids[256] = {};
    uint8_t lv[256] = {};
    Who() {
        std::lock_guard lock(g_mu);
        g_server_addrs = {{reinterpret_cast<uintptr_t>(ui), key_of(KILN_WORLD_SERVER, kPlayer)},
                          {reinterpret_cast<uintptr_t>(list), key_of(KILN_WORLD_SERVER, kPlayer)}};
        publish_owners_locked();
        std::lock_guard wait(g_wait_mu);
        g_recorded = {key_of(KILN_WORLD_SERVER, kPlayer)};
        g_shadow_waiting.clear();
    }
    bool learn(uint32_t id) { return hk_set(id, list, true, TREE) && (rebuild(), true); }
    bool forget(uint32_t id) { return hk_set(id, list, false, TREE) && (rebuild(), true); }
    void rebuild() {
        std::memset(ui, 0, sizeof ui);
        std::memcpy(ids, list + 4, sizeof ids);
        std::memcpy(lv, list + 0x804, sizeof lv);
        for (uint32_t id : ids)
            if (const int i = at(id); i > 0 && i < 256) ui[i / 8] |= static_cast<uint8_t>(1u << (i % 8));
    }
    // the game's single unlearn (S 0xbbab0): NodeSet, the rebuild, the connectivity check, undone on a no
    bool unlearn(uint32_t id) {
        if (!forget(id)) return false;
        if (hk_connected(ui, TREE)) return true;
        learn(id);
        return false;
    }
    bool join_check() {
        native_costs_only(true);
        const bool ok = hk_connected(ui, TREE);
        native_costs_only(false);
        return ok;
    }
    std::vector<uint32_t> repaired() {
        repair::Plan p, q;
        CHECK(repair_plan_for(list, ids, lv, 256, &p) && repair_plan_for_entity(KILN_WORLD_SERVER, kPlayer, ids, lv, 256, &q));
        CHECK(p.strip == q.strip);  // the join's repair and disconnected_native (the refund after an over-budget reset)
        std::vector<uint32_t> out;
        for (int s : p.strip) out.push_back(ids[s]);
        std::sort(out.begin(), out.end());
        return out;
    }
};
}  // namespace overflow_fixture

// The report's setup: a learned node below position 256 whose only path runs through a learned node past 255, and one Kiln node.
// The join is the guard's repair of the list, then the check: a "no" of the check there resets the character's whole tree.
void kiln395_an_unseen_node_never_disconnects_a_tree() {
    using namespace overflow_fixture;
    for (const bool listed : {false, true}) {  // the other mod keeps its learned nodes in its own store only, or in the game's list too
        Scope scope;
        far_in_list = listed;
        Who p;
        CHECK(p.learn(kNear) && p.learn(kFar) && p.learn(kHeld) && p.learn(kStart) && p.learn(kLeaf));
        CHECK(connected(p.ui, TREE));  // the mod that owns the tree says it is whole
        CHECK(p.repaired().empty());   // the join takes nothing out (own store only: it took `held`)
        CHECK(p.join_check());         // and the check passes (it said no: the whole tree reset)
        CHECK(p.unlearn(kLeaf));       // every unlearn was refused
        int32_t linked = -1;
        CHECK(t_linked(KILN_WORLD_SERVER, kPlayer, p.ui, TREE, 0, &linked) == KILN_OK && linked == 1);
        CHECK(t_linked(KILN_WORLD_SERVER, kPlayer, p.ui, TREE, kStart, &linked) == KILN_OK && linked == 1);
        CHECK(p.forget(kStart));       // list_connected: nothing hangs on the Kiln node
    }
}

// The game's "no" becomes a "yes" only through a learned Kiln bridge, and only where nothing past 255 may be cut off.
void kiln395_a_known_bridge_still_holds_and_the_other_answers_stand() {
    using namespace overflow_fixture;
    Scope scope;
    std::vector<std::string> logs;
    g_capture_logs = &logs;
    {
        // `held` hangs in the air and no learned Kiln node is linked with it: the other mod's no stands. The repair before the
        // check leaves it (it may hang on FAR), and the join still waits for carried Kiln nodes that could hold it.
        Who p;
        CHECK(p.learn(kNear) && p.learn(kHeld));
        CHECK(!p.join_check());
        CHECK(p.learn(kStart));
        asked = 0;
        CHECK(!p.join_check() && asked == 1);
        CHECK(p.repaired().empty());
        CHECK(t_set(KILN_WORLD_SERVER, kPlayer, nullptr, 0) == KILN_OK);
        CHECK(shadow_login_waits(p.list, p.ids, p.lv, 256));
        // they arrive: start - arm holds it
        CHECK(p.learn(kStart) && p.learn(kArm));
        CHECK(!shadow_login_waits(p.list, p.ids, p.lv, 256));
        CHECK(p.join_check() && p.repaired().empty());
    }
    {
        // a bridged game node (its own neighbour `gate` is not learned): the join and an unrelated unlearn still pass
        CHECK(t_set(KILN_WORLD_SERVER, kPlayer, nullptr, 0) == KILN_OK);
        theirs.clear();
        Who p;
        CHECK(p.learn(kStart) && p.learn(kArm) && p.learn(kBridged) && p.learn(kLeaf) && p.learn(kNear) && p.learn(kFarLeaf));
        CHECK(!connected(p.ui, TREE));
        CHECK(p.join_check());
        CHECK(p.unlearn(kLeaf));
        CHECK(!p.unlearn(kStart) && !p.unlearn(kArm));  // the bridge itself holds a node
        // unlearning `near` would cut FAR LEAF off, which Kiln can't see: the game's no stands, said once
        logs.clear();
        CHECK(!p.unlearn(kNear) && !p.unlearn(kNear));
        CHECK(theirs.count(kFarLeaf) == 1 && is(kNear, p.ui, TREE));
        CHECK(logs.size() == 1 && logs[0].find("past position 255") != std::string::npos);
    }
    {
        // a learned Kiln node on a game node: that game node can't be unlearned, wherever it sits, and others can
        for (const bool on_far : {false, true}) {
            set_tree(shadow_nodes(on_far), native_nodes());
            CHECK(t_set(KILN_WORLD_SERVER, kPlayer, nullptr, 0) == KILN_OK);
            theirs.clear();
            Who p;
            CHECK(p.learn(kNear) && (!on_far || p.learn(kFar)) && p.learn(kLeaf) && p.learn(kHang));
            CHECK(connected(p.ui, TREE) && p.join_check());
            CHECK(!p.unlearn(on_far ? kFar : kNear));
            CHECK(p.unlearn(kLeaf));
            CHECK(p.forget(kHang) && (!on_far || p.unlearn(kFar)) && p.unlearn(kNear));
        }
        set_tree(shadow_nodes(), native_nodes());
    }
    for (const bool listed : {false, true}) {
        // a node past 255 learned from the Kiln side: the join and an unrelated unlearn pass, the bridge can't be unlearned
        CHECK(t_set(KILN_WORLD_SERVER, kPlayer, nullptr, 0) == KILN_OK);
        theirs.clear(), far_in_list = listed;
        Who p;
        CHECK(p.learn(kStart) && p.learn(kFarArm) && p.learn(kFarTail) && p.learn(kLeaf));
        CHECK(!connected(p.ui, TREE));
        CHECK(p.join_check() && p.repaired().empty());
        CHECK(p.unlearn(kLeaf));
        CHECK(!p.unlearn(kFarArm));
        CHECK(!p.unlearn(kStart));
        // the Kiln nodes are gone (a mod removed): only a node the list itself shows cut off is taken out
        CHECK(t_set(KILN_WORLD_SERVER, kPlayer, nullptr, 0) == KILN_OK);
        CHECK(p.repaired() == (listed ? std::vector<uint32_t>{kFarTail} : std::vector<uint32_t>{}));
    }
    g_capture_logs = nullptr;
}

// The repair before the check keeps a node that a node past 255 may hold, and nobody has learned that one: the check's "no" would
// reset the whole tree. rescue_list takes out what the list shows cut off (save_repair.h rescue_plan), and the check says yes.
void kiln395_a_no_of_the_join_check_takes_out_only_what_is_not_linked() {
    using namespace overflow_fixture;
    Scope scope;
    Who p;
    CHECK(p.learn(kNear) && p.learn(kHeld) && p.learn(kLeaf));  // FAR, which holds `held`, is not learned
    CHECK(p.repaired().empty() && !p.join_check());
    repair::Plan listed;
    CHECK(repair_plan_for(p.list, p.ids, p.lv, 256, &listed, false));
    const repair::Plan plan = repair::rescue_plan(repair::make_graph(native_nodes()), listed, p.ids, p.lv, 256);
    CHECK(plan.strip.size() == 1 && p.ids[plan.strip[0]] == kHeld);
    if (!plan.strip.empty()) {  // as write_repair does
        std::memset(p.list + 4 + plan.strip[0] * 4, 0, 4);
        p.list[0x804 + plan.strip[0]] = 0;
        p.rebuild();
    }
    CHECK(p.join_check() && p.repaired().empty());
    CHECK(is(kNear, p.ui, TREE) && is(kLeaf, p.ui, TREE));  // the rest stays
}

// kiln#393 (a): cancelable pre-unlock guard before game-tree and shadow nodes unlock, with refusal ring + force scope.
// A tree over its points (trim_afford.h) gives back the game node a learned Kiln node hangs on only when nothing else is left; the
// Kiln node then goes with it. Left in the table it would hang on nothing, and refuse every later unlearn of the character.
void a_kiln_node_goes_with_the_game_node_that_held_it() {
    using namespace overflow_fixture;
    Scope scope;
    Who p;
    CHECK(p.learn(kNear) && p.learn(kLeaf) && p.learn(kStart) && p.learn(kHang));  // HANG on NEAR; START on a root
    CHECK(loose_shadow(p.list, p.ids, p.lv, 256).empty());
    for (int i = 0; i < 256; ++i)
        if (p.ids[i] == kNear) {
            std::memset(p.list + 4 + i * 4, 0, 4);
            p.list[0x804 + i] = 0;
        }
    p.rebuild();
    const auto loose = loose_shadow(p.list, p.ids, p.lv, 256);
    CHECK(loose == (std::vector<std::pair<uint32_t, uint8_t>>{{kHang, 1}}));
    CHECK(!p.unlearn(kLeaf));  // what a Kiln node left behind does
    const uint64_t before = g_seq;
    drop_loose_shadow(p.list, loose);
    CHECK(loose_shadow(p.list, p.ids, p.lv, 256).empty());
    KilnSkillsShadowChange c[4] = {};
    uint32_t n = 0;
    CHECK(t_changes(before, c, 4, &n) == KILN_OK && n == 1 && c[0].node == kHang && c[0].old_level == 1 && c[0].new_level == 0 &&
          c[0].reason == KILN_SKILLS_SHADOW_LOGIN && c[0].entity == kPlayer);
    CHECK(level_of(key_of(KILN_WORLD_SERVER, kPlayer), kStart) == 1);  // the others stay
    CHECK(p.unlearn(kLeaf));
    drop_loose_shadow(p.list, loose);  // gone already: nothing more to say
    int whose = 0;
    drop_loose_shadow(&whose, {{kStart, 1}});  // nobody's list
    CHECK(level_of(key_of(KILN_WORLD_SERVER, kPlayer), kStart) == 1);
}

void kiln393_pre_unlock_guard_allows_cancels_and_respects_force() {
    set_tree({}, {});
    t_cost_wait(0);
    t_cost_forget(KILN_WORLD_SERVER, kPlayer);
    t_cost_forget(KILN_WORLD_SERVER, kOther);
    init(&api, 1);
    set_native_cost(&native_node);
    // starts idle: no shadow nodes, no cost rules, no guard
    CHECK(gf_subs.empty() && !g_shadow_active.server());

    struct GuardState {
        int calls = 0;
        uint32_t deny_node = 0;
        uint8_t last_cur = 255, last_max = 255, last_shadow = 255;
        uint16_t last_cost = 0;
        const char* reason = "need mastery";
    } gs;
    auto cb = [](uint32_t world, KilnEntity entity, uint32_t node, uint8_t cur, uint8_t max_lv, uint16_t cost,
                 uint8_t is_shadow, char* reason_buf, size_t cap, void* user) -> int32_t {
        auto* s = static_cast<GuardState*>(user);
        ++s->calls;
        s->last_cur = cur;
        s->last_max = max_lv;
        s->last_cost = cost;
        s->last_shadow = is_shadow;
        if (world == KILN_WORLD_SERVER && entity == kPlayer && node == s->deny_node) {
            if (reason_buf && cap) std::snprintf(reason_buf, cap, "%s", s->reason);
            return 0;
        }
        return 1;
    };

    // arming the guard arms the hooks even with 0 shadow nodes and 0 cost rules
    CHECK(t_set_unlock_guard(1, cb, &gs) == KILN_OK);
    CHECK(!gf_subs.empty() && g_shadow_active.server());

    Player p;
    fresh(p, kPlayer);

    // native node vetoed: NodeSet returns false, refusal recorded in ring and thread-local buffer
    gs.deny_node = A;
    CHECK(!hk_set(A, p.list, true, TREE));
    CHECK(gs.calls == 1 && gs.last_cur == 0 && gs.last_max == 0 && gs.last_cost == 2 && gs.last_shadow == 0);
    p.rebuild();
    CHECK(!game_is(A, p.ui, TREE));
    char last_buf[192] = {};
    size_t last_len = 0;
    CHECK(t_last_unlock_refusal(last_buf, sizeof last_buf, &last_len) == KILN_OK && std::string(last_buf) == "need mastery");
    KilnSkillsUnlockRefusal refs[8] = {};
    uint32_t rcount = 0;
    CHECK(t_unlock_refusals(0, refs, 8, &rcount) == KILN_OK && rcount == 1);
    CHECK(refs[0].entity == kPlayer && refs[0].node == A && std::string(refs[0].reason) == "need mastery");
    const uint64_t seq1 = refs[0].seq;

    // native node allowed: unlocks normally and advances level
    CHECK(hk_set(B, p.list, true, TREE));
    CHECK(gs.calls == 2 && gs.last_cur == 0 && gs.last_max == 3 && gs.last_cost == 3 && gs.last_shadow == 0);
    CHECK(hk_set(B, p.list, true, TREE));
    CHECK(gs.calls == 3 && gs.last_cur == 1);

    // forced unlock skips the guard even for a denied node
    CHECK(t_unlock_force_scope(1) == KILN_OK);
    CHECK(hk_set(A, p.list, true, TREE));
    CHECK(t_unlock_force_scope(0) == KILN_OK);
    CHECK(gs.calls == 3);  // guard did not run
    p.rebuild();
    CHECK(game_is(A, p.ui, TREE));

    // scratch list (unmapped component, key == 0) never invokes the guard
    Player scratch;
    CHECK(hk_set(B, scratch.list, true, TREE));
    CHECK(gs.calls == 3);

    // shadow node vetoed and allowed
    constexpr uint32_t S = 0x55550001u;
    set_tree({ShadowNode{S, 4, 2, 256, {{A, true}}, {}, false}}, {});
    gs.deny_node = S;
    gs.reason = "shadow blocked";
    CHECK(!hk_set(S, p.list, true, TREE));
    CHECK(gs.calls == 4 && gs.last_cur == 0 && gs.last_max == 2 && gs.last_cost == 4 && gs.last_shadow == 1);
    CHECK(level_of(key_of(KILN_WORLD_SERVER, kPlayer), S) == 0);
    CHECK(t_unlock_refusals(seq1, refs, 8, &rcount) == KILN_OK && rcount == 1);
    CHECK(refs[0].node == S && std::string(refs[0].reason) == "shadow blocked");

    gs.deny_node = 0;
    CHECK(hk_set(S, p.list, true, TREE));
    CHECK(gs.calls == 5 && level_of(key_of(KILN_WORLD_SERVER, kPlayer), S) == 1);

    // unlearn skips the guard
    CHECK(hk_set(S, p.list, false, TREE));
    CHECK(gs.calls == 5 && level_of(key_of(KILN_WORLD_SERVER, kPlayer), S) == 0);

    // Revocation may land between hook entry and the guard. No further callback or late registration.
    CHECK(t_set_unlock_guard(987654, cb, &gs) == KILN_OK);
    kiln::retire::mark(987654);
    std::string reason;
    CHECK(check_unlock_guard(key_of(KILN_WORLD_SERVER, kPlayer), S, 0, 1, 1, true, &reason) && gs.calls == 5);
    retire_guard(987654);
    CHECK(!g_guard_on.load() && t_set_unlock_guard(987654, cb, &gs) == KILN_ERR_REVOKED);

    // clearing shadow tree and guard disarms hooks cleanly
    set_tree({}, {});
    CHECK(t_set_unlock_guard(1, nullptr, nullptr) == KILN_OK);
    CHECK(gf_subs.empty() && !g_shadow_active.server());
}

// kiln#393 (b): named point pools count each pool on its own across unlock, unlearn, respec, shadow nodes,
// Progression.Unlock (cost_unlock), and keep players' learned skills safe at LoginCheck even when a pool is removed.
void kiln393_named_pools_unlock_unlearn_respec_and_removed_pool_save_safety() {
    set_tree({}, {});
    t_cost_wait(0);
    t_cost_forget(KILN_WORLD_SERVER, kPlayer);
    t_cost_forget(KILN_WORLD_SERVER, kOther);
    init(&api, 1);
    set_native_cost(&native_node);
    CHECK(gf_subs.empty() && !g_shadow_active.server());

    // Define pool "utility" and assign native node A (cost 2) and shadow node S (cost 3, max 2) to it.
    CHECK(t_pool_define(kstr("utility"), kstr("Utility")) == KILN_OK);
    CHECK(t_pool_set_node(A, kstr("utility")) == KILN_OK);
    constexpr uint32_t S = 0x66660001u;
    set_tree({ShadowNode{S, 3, 2, 256, {{A, true}}, {}, false}}, {});
    CHECK(t_pool_set_node(S, kstr("utility")) == KILN_OK);

    Player p;
    fresh(p, kPlayer);
    CHECK(t_pool_set_total(KILN_WORLD_SERVER, kPlayer, kstr("utility"), 5) == KILN_OK);

    // Unlock A (cost 2) through the game's unlock flow:
    // Reachable notes pending game_discount = 2; PointsSpent returns -2 so spent + 2 == 0 <= 0 (works with 0 vanilla points!).
    p.rebuild();
    CHECK(hk_reach(A, p.ui, TREE));
    const int32_t check_spent = hk_spent(p.ui, p.ui + 0x20, TREE);
    CHECK(check_spent + 2 == 0);
    CHECK(hk_set(A, p.list, true, TREE));
    // Vanilla PointsSpent stays 0 (pool paid for A!), utility pool spent is 2.
    CHECK(spent(p) == 0);
    int32_t u_spent = -1;
    CHECK(t_pool_spent(KILN_WORLD_SERVER, kPlayer, kstr("utility"), &u_spent) == KILN_OK && u_spent == 2);

    // Unlock shadow node S level 1 (cost 3): utility spent becomes 5/5, vanilla PointsSpent stays 0.
    p.rebuild();
    CHECK(hk_reach(S, p.ui, TREE));
    CHECK(hk_spent(p.ui, p.ui + 0x20, TREE) + 3 == 0);
    CHECK(hk_set(S, p.list, true, TREE));
    CHECK(spent(p) == 0);
    CHECK(t_pool_spent(KILN_WORLD_SERVER, kPlayer, kstr("utility"), &u_spent) == KILN_OK && u_spent == 5);

    // Attempting S level 2 (needs 3, 0 available in utility) is refused with a clear reason naming the pool!
    p.rebuild();
    CHECK(hk_reach(S, p.ui, TREE));
    CHECK(!hk_set(S, p.list, true, TREE));
    char why[192] = {};
    size_t wlen = 0;
    CHECK(t_last_unlock_refusal(why, sizeof why, &wlen) == KILN_OK);
    CHECK(std::string(why).find("Utility") != std::string::npos && std::string(why).find("needs 3") != std::string::npos);
    CHECK(level_of(key_of(KILN_WORLD_SERVER, kPlayer), S) == 1);

    // Unlock vanilla node B (cost 3, no pool): vanilla PointsSpent becomes 3, utility spent stays 5.
    CHECK(game_unlock(p, B) == 0);
    CHECK(spent(p) == 3);
    CHECK(t_pool_spent(KILN_WORLD_SERVER, kPlayer, kstr("utility"), &u_spent) == KILN_OK && u_spent == 5);

    // Unlearn shadow node S: utility spent drops 5 -> 2 (refunded to utility), vanilla stays 3.
    CHECK(hk_set(S, p.list, false, TREE));
    CHECK(t_pool_spent(KILN_WORLD_SERVER, kPlayer, kstr("utility"), &u_spent) == KILN_OK && u_spent == 2);
    CHECK(spent(p) == 3);

    // Progression.Unlock (cost_unlock) charges 0 vanilla points for pool node S and records pool payment!
    t_scope(KILN_WORLD_SERVER, kPlayer);
    uint32_t vanilla_charge = 99;
    CHECK(t_cost_unlock(KILN_WORLD_SERVER, kPlayer, S, TREE, 1, &vanilla_charge) == KILN_OK && vanilla_charge == 0);
    CHECK(hk_set(S, p.list, true, TREE));
    t_scope(0, 0);
    CHECK(spent(p) == 3);
    CHECK(t_pool_spent(KILN_WORLD_SERVER, kPlayer, kstr("utility"), &u_spent) == KILN_OK && u_spent == 5);

    // Save/load pool ledger and REMOVE the pool (simulating uninstalling the pool mod!):
    // Native node A MUST remain discounted during LoginCheck so the game never wipes the player's tree!
    KilnSkillsPoolPaid saved[16] = {};
    uint32_t scount = 0;
    CHECK(t_pool_paid(KILN_WORLD_SERVER, kPlayer, saved, 16, &scount) == KILN_OK && scount == 2);
    CHECK(t_pool_remove(kstr("utility")) == KILN_OK);
    CHECK(t_pool_forget(KILN_WORLD_SERVER, kPlayer) == KILN_OK);
    // Simulate reload on join with 0 defined pools:
    CHECK(t_pool_paid_set(KILN_WORLD_SERVER, kPlayer, saved, scount) == KILN_OK);
    native_costs_only(true);  // inside LoginCheck: native nodes only
    p.rebuild();
    // Native nodes unlocked are A (cost 2, pool-paid -> discounted by 2) + B (cost 3, vanilla) => LoginCheck sees 3!
    CHECK(hk_spent(p.ui, p.ui + 0x20, TREE) == 3);
    native_costs_only(false);

    // Progression.Respec (t_reset) clears shadow levels AND pool ledger so all pools return to 0!
    uint32_t cleared_levels = 0;
    CHECK(shadow::t_reset(KILN_WORLD_SERVER, kPlayer, &cleared_levels) == KILN_OK && cleared_levels == 1);
    CHECK(t_pool_spent(KILN_WORLD_SERVER, kPlayer, kstr("utility"), &u_spent) == KILN_OK && u_spent == 0);
    CHECK(t_pool_paid(KILN_WORLD_SERVER, kPlayer, saved, 16, &scount) == KILN_OK && scount == 0);

    // Clean up
    set_tree({}, {});
    CHECK(t_pool_wait(0) == KILN_OK);
    CHECK(t_pool_forget(KILN_WORLD_SERVER, kPlayer) == KILN_OK);
    CHECK(gf_subs.empty() && !g_shadow_active.server());
}

// Review hardening (kiln#393): node price updates up/down, remove+re-add, missing record backfill, unrecoverable
// over-budget login reset notice, remote client node-pool sync, refusal ring wrap, and zero-overhead idle path.
void kiln393_price_changes_remove_readd_backfill_client_nodes_and_ring_wrap() {
    set_tree({}, {});
    t_cost_wait(0);
    t_pool_wait(0);
    t_cost_forget(KILN_WORLD_SERVER, kPlayer);
    t_pool_forget(KILN_WORLD_SERVER, kPlayer);
    t_pool_forget(KILN_WORLD_SERVER, kOther);
    use_side(KILN_SIDE_SERVER);
    CHECK(init(&api, 1));
    set_native_cost(&native_node);

    // 1. Hover-tracking callback tracks active pool state; empty pool_paid_set stays idle and does not bump pool_seq.
    static int hover_on_calls = 0, hover_off_calls = 0;
    static bool hover_state = false;
    hover_on_calls = hover_off_calls = 0;
    hover_state = false;
    set_pool_active_cb([](bool on) {
        hover_state = on;
        if (on) ++hover_on_calls;
        else ++hover_off_calls;
    });
    CHECK(!hover_state);
    const uint64_t seq_idle = t_pool_seq();
    KilnSkillsPoolPaid empty_row{};
    CHECK(t_pool_paid_set(KILN_WORLD_SERVER, kPlayer, &empty_row, 0) == KILN_OK);
    CHECK(t_pool_seq() == seq_idle && gf_subs.empty() && !hover_state);

    // 2. Price updates up (2->5) and down (2->1): LoginCheck never resets and never grants phantom free vanilla points.
    CHECK(t_pool_define(kstr("utility"), kstr("Utility")) == KILN_OK);
    CHECK(hover_state && hover_on_calls >= 1);
    CHECK(t_pool_set_node(A, kstr("utility")) == KILN_OK);
    Player p;
    fresh(p, kPlayer);
    CHECK(t_pool_set_total(KILN_WORLD_SERVER, kPlayer, kstr("utility"), 10) == KILN_OK);
    CHECK(game_unlock(p, A) == -2);  // A unlocked from utility at price 2
    CHECK(game_unlock(p, B) == 0);   // B unlocked with vanilla points at price 3
    CHECK(spent(p) == 3);

    g_price_a = 5;  // mod updated A's price from 2 -> 5
    native_costs_only(true);
    CHECK(spent(p) == 3);  // LoginCheck sees 5 + 3 - 5 = 3 (no reset!)
    native_costs_only(false);
    int32_t u_spent = -1;
    CHECK(t_pool_spent(KILN_WORLD_SERVER, kPlayer, kstr("utility"), &u_spent) == KILN_OK && u_spent == 2);

    g_price_a = 1;  // mod updated A's price from 5 -> 1
    native_costs_only(true);
    CHECK(spent(p) == 3);  // LoginCheck sees 1 + 3 - 1 = 3 (NOT 1 + 3 - 2 = 2: no phantom free vanilla point!)
    native_costs_only(false);

    // Unlearn A: refunds exact 2 pool points, vanilla spent stays 3.
    CHECK(hk_set(A, p.list, false, TREE));
    CHECK(t_pool_spent(KILN_WORLD_SERVER, kPlayer, kstr("utility"), &u_spent) == KILN_OK && u_spent == 0);
    CHECK(spent(p) == 3);
    g_price_a = 2;

    // 3. Remove pool mod, unlearn a node while removed, then re-add pool mod: pool spent matches remaining nodes.
    CHECK(t_pool_set_node(B, kstr("utility")) == KILN_OK);
    fresh(p, kPlayer);
    CHECK(t_pool_set_total(KILN_WORLD_SERVER, kPlayer, kstr("utility"), 10) == KILN_OK);
    CHECK(game_unlock(p, A) == -2);  // A (2) from utility
    CHECK(game_unlock(p, B) == -3);  // B L1 (3) from utility -> total 5
    CHECK(spent(p) == 0);
    KilnSkillsPoolPaid saved[16] = {};
    uint32_t scount = 0;
    CHECK(t_pool_paid(KILN_WORLD_SERVER, kPlayer, saved, 16, &scount) == KILN_OK && scount == 2);
    CHECK(t_pool_remove(kstr("utility")) == KILN_OK);
    CHECK(t_pool_set_node(A, kstr("")) == KILN_OK);
    CHECK(t_pool_set_node(B, kstr("")) == KILN_OK);
    CHECK(t_pool_forget(KILN_WORLD_SERVER, kPlayer) == KILN_OK);
    CHECK(t_pool_paid_set(KILN_WORLD_SERVER, kPlayer, saved, scount) == KILN_OK);
    CHECK(spent(p) == 0);  // still discounted while mod is removed
    CHECK(hk_set(B, p.list, false, TREE));  // unlearn B while mod is removed -> pops B's pool row
    CHECK(spent(p) == 0);
    // Re-add pool mod: utility spent must be 2 (only A), not 5!
    CHECK(t_pool_define(kstr("utility"), kstr("Utility")) == KILN_OK);
    CHECK(t_pool_set_node(A, kstr("utility")) == KILN_OK);
    CHECK(t_pool_spent(KILN_WORLD_SERVER, kPlayer, kstr("utility"), &u_spent) == KILN_OK && u_spent == 2);

    // 4. Crash / missing skillPoolPaid record (or character arriving from another server with same pool mod):
    // backfill_missing_pools recovers A once and is bounded to 1 attempt per (unlocked, key).
    CHECK(t_pool_forget(KILN_WORLD_SERVER, kPlayer) == KILN_OK);
    CHECK(spent(p) == 2);  // missing record -> LoginCheck would see 2 vanilla spent
    const uint64_t seq_before_bf = t_pool_seq();
    CHECK(backfill_missing_pools(p.list, TREE));
    CHECK(t_pool_seq() == seq_before_bf + 1);
    CHECK(spent(p) == 0);
    CHECK(t_pool_spent(KILN_WORLD_SERVER, kPlayer, kstr("utility"), &u_spent) == KILN_OK && u_spent == 2);
    CHECK(!backfill_missing_pools(p.list, TREE));  // bounded: never loops forever

    // 5. Over-budget login reset notice (node == 0) works both when mapped and via direct entity resolution.
    KilnSkillsUnlockRefusal rbuf[64] = {};
    uint32_t rcount = 0;
    CHECK(t_unlock_refusals(0, rbuf, 64, &rcount) == KILN_OK);
    const uint64_t rseq0 = rcount ? rbuf[rcount - 1].seq : 0;
    CHECK(record_login_reset_notice(p.list));
    record_login_reset_notice_entity(kOther);
    CHECK(t_unlock_refusals(rseq0, rbuf, 64, &rcount) == KILN_OK && rcount == 2);
    CHECK(rbuf[0].entity == kPlayer && rbuf[0].node == 0 && std::string(rbuf[0].reason).find("reset for free") != std::string::npos);
    CHECK(rbuf[1].entity == kOther && rbuf[1].node == 0);

    // 6. Refusal ring buffer wraparound past 64 entries keeps exact newest 64 without off-by-one stale slot.
    const uint64_t wrap_base = rbuf[1].seq;
    for (int i = 0; i < 70; ++i) {
        record_refusal(key_of(KILN_WORLD_SERVER, kPlayer), static_cast<uint32_t>(0x100 + i), "wrap");
    }
    CHECK(t_unlock_refusals(wrap_base, rbuf, 64, &rcount) == KILN_OK && rcount == 64);
    CHECK(rbuf[0].seq == wrap_base + 7 && rbuf[63].seq == wrap_base + 70);

    // Clean up server pool state -> hover callback returns to false.
    CHECK(t_pool_remove(kstr("utility")) == KILN_OK);
    CHECK(t_pool_set_node(A, kstr("")) == KILN_OK);
    CHECK(t_pool_wait(0) == KILN_OK);
    CHECK(t_pool_forget(KILN_WORLD_SERVER, kPlayer) == KILN_OK);
    CHECK(!hover_state && gf_subs.empty());

    // 7. Remote Kiln 1.0 client without the pool mod installed: t_pool_client_nodes enables 0-vanilla prediction.
    use_side(KILN_SIDE_CLIENT);
    CHECK(init(&api, 1));
    set_native_cost(&native_node);
    Player cp;
    std::memset(cp.list, 0, sizeof cp.list);
    cp.rebuild();
    {
        std::lock_guard lock(g_mu);
        const uint64_t ckey = key_of(KILN_WORLD_CLIENT, kPlayer);
        g_client_key.store(ckey, std::memory_order_release);
        g_client_addrs = {{reinterpret_cast<uintptr_t>(cp.ui), ckey}, {reinterpret_cast<uintptr_t>(cp.list), ckey}};
        publish_owners_locked();
    }
    KilnSkillsClientPool cpool{};
    std::snprintf(cpool.pool_id, sizeof cpool.pool_id, "utility");
    std::snprintf(cpool.display_name, sizeof cpool.display_name, "Utility");
    cpool.total = 5;
    cpool.spent = 0;
    KilnSkillsClientNodePool cnode{};
    cnode.node = A;
    std::snprintf(cnode.pool_id, sizeof cnode.pool_id, "utility");
    CHECK(t_pool_client_set(&cpool, 1, 0) == KILN_OK);
    CHECK(t_pool_client_nodes(&cnode, 1) == KILN_OK);
    // Reachable notes pending pool discount 2 -> PointsSpent returns -2 so -2 + 2 == 0 (affordable with 0 vanilla pts!)
    CHECK(hk_reach(A, cp.ui, TREE));
    CHECK(hk_spent(cp.ui, cp.ui + 0x20, TREE) + 2 == 0);
    // Disconnect cleanup disarms all hooks cleanly.
    CHECK(t_pool_client_nodes(nullptr, 0) == KILN_OK);
    CHECK(t_pool_client_set(nullptr, 0, 0) == KILN_OK);
    CHECK(gf_subs.empty() && !g_shadow_active.client());

    set_pool_active_cb(nullptr);
    use_side(KILN_SIDE_SERVER);
    CHECK(init(&api, 1));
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
    active_to_idle_clears_stale_owners_and_marks_scan_stale();
    concurrent_idle_during_pre_does_not_resurrect_owners();
    kiln323_bidirectional_bridge_unlock_and_unlearn();
    kiln323_login_check_native_only_and_wait();
    kiln323_fallback_when_tree_connected_unavailable();
    kiln355_a_mod_root_is_never_taken_and_starts_its_section();
    kiln395_an_unseen_node_never_disconnects_a_tree();
    kiln395_a_known_bridge_still_holds_and_the_other_answers_stand();
    kiln395_a_no_of_the_join_check_takes_out_only_what_is_not_linked();
    a_kiln_node_goes_with_the_game_node_that_held_it();
    kiln393_pre_unlock_guard_allows_cancels_and_respects_force();
    kiln393_named_pools_unlock_unlearn_respec_and_removed_pool_save_safety();
    kiln393_price_changes_remove_readd_backfill_client_nodes_and_ring_wrap();
    std::printf("test_unlock_cost: %d PASS, %d FAIL\n", pass, fail);
    return fail ? 1 : 0;
}
