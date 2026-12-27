// SPDX-License-Identifier: MIT
// What a container can be upgraded to: the rules (container_upgrade_logic.h), and the production hooks (container_upgrade.cpp)
// on the host with a fake game: one frame of its request function, its transaction and its bases. C++ exceptions model the
// guarded calls, not Windows SEH.
#include <cstdint>
#include <map>
#include <optional>
#include <string>
#include <string_view>
inline unsigned long GetExceptionCode() { return 0; }
#define EXCEPTION_EXECUTE_HANDLER 1
#include "gf_test_shim.h"
#include "../container_upgrade.cpp"

namespace kitems {
Engine E;
namespace {
using namespace upgrades;
int passed = 0, failed = 0;
#define CHECK(x) ((x) ? ++passed : (++failed, std::printf("FAIL line %d: %s\n", __LINE__, #x)))

// ---- the fake game ----
constexpr int64_t kWorldStorage = 0x100;
alignas(16) uint8_t world_mem[0x400] = {};   // the server's world
alignas(16) uint8_t client_mem[0x400] = {};  // a player's own copy
alignas(16) uint8_t prediction_mem[0x400] = {};
std::map<uint32_t, containers::Guid16> placed;      // entity -> template
std::map<uint32_t, uint32_t> first_page;            // entity -> its first page
std::map<uint32_t, int32_t> stock;                  // basestock's placed values
std::string kind_stock;                             // a template with a live value, by its first byte
int32_t base_here = 1;
bool hosting = true, can_add = true, rolls = false, set_fails = false, wrap_fails = false;
int commits = 0, prepared = 0, wraps = 0, rollbacks = 0, double_finish = 0;
struct Payment {
    void* context;
    int bag, chest;
};
int bag = 0, chest = 0;
void* given_storage = nullptr;
void* template_answer = nullptr;
KilnApi fake_api{};
uint32_t KILN_CALL side() { return KILN_SIDE_CLIENT; }
uintptr_t KILN_CALL fake_world(uint32_t kind) {
    if (kind == KILN_WORLD_PREDICTION) return reinterpret_cast<uintptr_t>(prediction_mem);
    return kind == KILN_WORLD_CLIENT ? reinterpret_cast<uintptr_t>(client_mem) : 0;
}
KilnResult KILN_CALL wrap_call(KilnOwner, KilnStr, const KilnHookOrder*, void*, void** original, KilnHandle* out) {
    ++wraps;
    if (wrap_fails) return KILN_ERR_UNAVAILABLE;
    *original = reinterpret_cast<void*>(+[](void*, void*) { return template_answer; });
    *out = 5;
    return KILN_OK;
}

containers::Guid16 guid(uint8_t first) {
    containers::Guid16 g;
    g.b[0] = first;
    g.b[15] = 1;
    return g;
}
KilnContainerOffer offer(uint8_t recipe, uint8_t target, uint32_t id) {
    KilnContainerOffer o{};
    std::memcpy(o.recipe, guid(recipe).b, 16);
    std::memcpy(o.target, guid(target).b, 16);
    o.recipe_id = id;
    return o;
}

// one press of the button: PlayerInput's request, the function's frame, its registers
struct Press {
    uint8_t action[0x40] = {};
    alignas(16) uint8_t frame[0x200] = {};
    void* ctx[1] = {&world_mem};  // the job, which the fake storage call ignores
    KilnRegisters r{};
    bool reached = false, spawned = false, back = false;
    Press(uint32_t container, uint32_t recipe, uint8_t target, uint32_t player = 9) {
        std::memcpy(action, &container, 4);
        std::memcpy(action + 4, guid(target).b, 16);
        std::memcpy(action + 20, &recipe, 4);
        std::memcpy(frame + F.player, &player, 4);
        r.rbp = reinterpret_cast<uintptr_t>(frame);
        r.rdi = reinterpret_cast<uintptr_t>(action);
        r.r13 = reinterpret_cast<uintptr_t>(ctx);
        r.rbx = 0xabcd0001;
    }
    // the game's own way through: refused, or paid and then a new container, or paid and taken back
    void run(bool affordable = true, bool close_before_paid = false) {
        Actions::ModifyEvent ask(&r, 0);
        on_request(ask);
        ask.flush_(&r);
        if (!(r.rbx & 0xff)) return;
        reached = true;
        auto* payment = new (frame + F.tx) Payment{ctx, 3, 7};
        bag -= payment->bag;
        chest -= payment->chest;
        if (close_before_paid) hosting = false;
        r.rdi = affordable ? 0x7701 : 0x7700;
        Paid::ModifyEvent paid(&r, 0);
        on_paid(paid);
        paid.flush_(&r);
        ((r.rdi & 0xff) ? spawned : back) = true;
        if (back) gf::items::inventoryRollback::invoke_for_test(payment);
    }
};
std::vector<gf::ScopedFake> fakes;
std::optional<gf::ScopedFake> commit_fake;  // without it the call answers an error, as on a build where it is not found
void reset() {
    fakes.clear();
    commit_fake.reset();
    gf_test_shim::reset();
    static KilnGateFunctionsApi functions = *gf_test_shim::api();
    functions.wrap_call = &wrap_call;
    gf::bind(&functions);
    gf_test_shim::set_tap_addr(gf::gameplay::inventoryActions::kStableId, Actions::kTapIndex, 0x1000);
    gf_test_shim::set_tap_addr(gf::gameplay::inventoryActions::kStableId, Paid::kTapIndex, 0x2000);
    fakes.push_back(gf::items::jobStorage::set_fake([](void*) -> gf::CallResult<void*> { return {KILN_OK, given_storage}; }));
    commit_fake.emplace(gf::items::inventoryCommit::set_fake([](void* p) {
        ++commits;
        *static_cast<Payment*>(p) = {};  // InventoryCommit clears the context and the op count
    }));
    fakes.push_back(gf::items::inventoryRollback::set_fake([](void* p) {
        auto& tx = *static_cast<Payment*>(p);
        if (!tx.context) ++double_finish;  // CommitEvents dereferences it even with zero ops
        ++rollbacks;
        bag += tx.bag;
        chest += tx.chest;
        tx = {};
    }));
    fakes.push_back(gf::world::getComponent::set_fake([](void* out, void*, uint32_t, uint32_t entity) -> gf::CallResult<void*> {
        static uint32_t links[21];
        std::memset(links, 0, sizeof links);
        links[0] = first_page[entity];
        links[1] = 71;
        *static_cast<PtrLen*>(out) = {links, sizeof links};
        return {KILN_OK, out};
    }));
    E.world_storage = kWorldStorage;
    F = Fields{4, 20, 0x40, 0x80, 0, 8};
    given_storage = world_mem + kWorldStorage;
    placed = {{500, guid(1)}, {501, guid(1)}, {600, guid(6)}};
    first_page = {{500, 70}, {501, 501}, {600, 80}};
    stock.clear();
    kind_stock.clear();
    base_here = 1;
    hosting = can_add = true;
    rolls = set_fails = wrap_fails = false;
    commits = prepared = wraps = 0;
    rollbacks = double_finish = 0;
    bag = chest = 10;
    template_answer = nullptr;
    g_table.store(std::make_shared<const Table>());
    g_any.store(false);
    world_closed();
    g_ready = true;
    g_installed = g_failed = false;
    t_pending = {};
}
std::vector<KilnContainerUpgrade> rows() {
    std::vector<KilnContainerUpgrade> out(8);
    out.resize(take(out.data(), 8));
    return out;
}

// ---- the rules ----
void the_request_has_to_be_an_offer() {
    Kind k;
    k.bigger = {guid(0x20), guid(2), 77};
    k.stock = {guid(0x21), guid(1), 78};
    CHECK(asked(k, 77, guid(2)) == Ask::Bigger && asked(k, 78, guid(1)) == Ask::Stock);
    CHECK(asked(k, 78, guid(2)) == Ask::None && asked(k, 77, guid(1)) == Ask::None && asked(k, 77, guid(3)) == Ask::None);
    CHECK(asked(k, 0, Guid16{}) == Ask::None && asked(Kind{}, 0, Guid16{}) == Ask::None);  // nothing offered is nothing asked
}
void what_is_refused() {
    CHECK(refuse(Ask::None, {}) == Refuse::NotOffered);
    CHECK(refuse(Ask::Bigger, {.base = 0, .stock_now = true, .stock_ok = false}) == Refuse::No);  // a bigger one needs none of it
    CHECK(refuse(Ask::Bigger, {.own_page = true}) == Refuse::OwnPage);
    CHECK(refuse(Ask::Stock, {.base = 1, .own_page = true}) == Refuse::No);  // it stays: its own page stays with it
    CHECK(refuse(Ask::Stock, {.base = -1}) == Refuse::StockOff && refuse(Ask::Stock, {.base = 0}) == Refuse::NoBase);
    CHECK(refuse(Ask::Stock, {.base = 1, .stock_now = true}) == Refuse::AlreadyStock);
    CHECK(refuse(Ask::Stock, {.base = 1, .stock_ok = false}) == Refuse::StockOff);
    uint32_t links[kLinks] = {70, 71};
    CHECK(!own_page(links, 500) && !own_page(links, 70) && own_page(links, 71) && !own_page(links, 0));
}
void what_the_window_reads() {
    Kind k;
    k.bigger = {guid(0x20), guid(2), 77};
    k.stock = {guid(0x21), guid(1), 78};
    uint8_t part[kPartSize];
    fill(k, false, part);
    CHECK(part[0] == 0x20 && part[16] == 2 && part[32] == 0x21 && part[48] == 1);
    fill(k, true, part);
    CHECK(part[0] == 0x20 && part[32] == 0 && part[48] == 0);
    fill(Kind{}, false, part);
    CHECK(std::all_of(part, part + kPartSize, [](uint8_t b) { return b == 0; }));
}

// ---- the hooks ----
void nothing_is_hooked_before_the_first_offer() {
    reset();
    CHECK(gf_test_shim::state().tap_sub_attempts == 0 && wraps == 0 && take(nullptr, 0) == 0);
    const auto up = offer(0x20, 2, 77);
    CHECK(set(guid(1).b, &up, nullptr) == KILN_OK && gf_test_shim::state().tap_sub_attempts == 2 && wraps == 1 && prepared == 0);
    CHECK(set(guid(3).b, nullptr, nullptr) == KILN_OK && gf_test_shim::state().tap_sub_attempts == 2 && wraps == 1);
    CHECK(drop(guid(3).b) == KILN_OK && drop(guid(3).b) == KILN_ERR_NOT_FOUND);
}
void a_hook_that_does_not_go_in_leaves_nothing() {
    reset();
    wrap_fails = true;
    const auto up = offer(0x20, 2, 77);
    char why[64];
    CHECK(status(why, sizeof why) == 1);
    CHECK(set(guid(1).b, &up, nullptr) == KILN_ERR_UNAVAILABLE && !g_any.load() && status(why, sizeof why) == 0 && why[0]);
    CHECK(set(guid(1).b, &up, nullptr) == KILN_ERR_UNAVAILABLE && wraps == 1);
}
void offers_that_make_no_sense() {
    reset();
    const auto self = offer(0x20, 1, 77), other = offer(0x21, 2, 78), nothing = offer(0, 0, 0);
    KilnContainerOffer empty{};
    empty.recipe_id = 4;
    CHECK(set(guid(1).b, &self, nullptr) == KILN_ERR_INVALID_ARGUMENT);       // bigger is another container
    CHECK(set(guid(1).b, nullptr, &other) == KILN_ERR_INVALID_ARGUMENT);      // crafting stock is the same one
    CHECK(set(guid(1).b, &empty, nullptr) == KILN_ERR_INVALID_ARGUMENT && set(nullptr, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(set(guid(1).b, &nothing, nullptr) == KILN_OK);
}
void a_bigger_container() {
    reset();
    const auto up = offer(0x20, 2, 77);
    set(guid(1).b, &up, nullptr);
    set_step(33);
    Press p(500, 77, 2);
    p.run();
    CHECK(p.spawned && !p.back && commits == 0 && (p.r.rbx >> 8) == 0xabcd00 && (p.r.rdi >> 8) == 0x77);  // the game's own way, untouched
    const auto got = rows();
    CHECK(got.size() == 1 && got[0].container == 500 && got[0].player == 9 && got[0].what == KILN_UPGRADE_BIGGER && got[0].why == 0 &&
          got[0].at[1] == 2 && got[0].target[0] == 2 && got[0].step == 33);
    CHECK(rows().empty());
    // not enough material: nothing is said and nothing happens
    set_step(34);
    Press poor(500, 77, 2);
    poor.run(false);
    CHECK(poor.back && rows().empty());
    // another template than the offer's, the offer's template with another recipe
    for (Press q : {Press(500, 77, 3), Press(500, 78, 2)}) {
        q.run();
        const auto r = rows();
        CHECK(!q.reached && r.size() == 1 && r[0].what == KILN_UPGRADE_REFUSED && r[0].why == KILN_UPGRADE_NOT_OFFERED);
    }
    // The engine copies a self-held first page but no later one.
    Press own(501, 77, 2);
    own.run();
    CHECK(own.spawned && rows().size() == 1);
    placed[71] = guid(1);
    Press unsafe(71, 77, 2);
    unsafe.run();
    const auto r = rows();
    CHECK(!unsafe.reached && r.size() == 1 && r[0].why == KILN_UPGRADE_OWN_PAGE);
    // the game's own chests are the game's
    Press theirs(600, 1, 7);
    theirs.run();
    CHECK(theirs.spawned && rows().empty());
}
void no_upgrade_at_all() {
    reset();
    set(guid(1).b, nullptr, nullptr);
    Press p(500, 1234, 7);  // the game's own upgrade, out of the template it was made from
    p.run();
    const auto r = rows();
    CHECK(!p.reached && r.size() == 1 && r[0].why == KILN_UPGRADE_NOT_OFFERED);
}
void crafting_stock() {
    reset();
    const auto up = offer(0x21, 1, 78);
    CHECK(set(guid(1).b, nullptr, &up) == KILN_OK && prepared == 1);
    Press p(501, 78, 1);  // a small one: its items lie in itself
    p.run();
    CHECK(p.reached && !p.spawned && p.back && commits == 1 && stock[501] == 1);
    CHECK(!double_finish && !rollbacks && bag == 7 && chest == 3);
    auto r = rows();
    CHECK(r.size() == 1 && r[0].what == KILN_UPGRADE_STOCK && r[0].container == 501 && r[0].target[0] == 1 && r[0].incarnation == 42);
    // pressed twice: paid once
    set_step(35);
    Press again(501, 78, 1);
    again.run();
    r = rows();
    CHECK(!again.reached && commits == 1 && r.size() == 1 && r[0].why == KILN_UPGRADE_ALREADY_STOCK);
    // not enough material
    Press poor(500, 78, 1);
    poor.run(false);
    CHECK(poor.back && commits == 1 && !stock.count(500) && rows().empty());
    CHECK(rollbacks == 1 && bag == 7 && chest == 3);
    // no base
    base_here = 0;
    Press outside(500, 78, 1);
    outside.run();
    r = rows();
    CHECK(!outside.reached && commits == 1 && r.size() == 1 && r[0].why == KILN_UPGRADE_NO_BASE);
    base_here = -1;
    Press lost_base(500, 78, 1);
    lost_base.run();
    r = rows();
    CHECK(!lost_base.reached && commits == 1 && r.size() == 1 && r[0].why == KILN_UPGRADE_STOCK_OFF);
    base_here = 1;
    // crafting stock is off here
    can_add = false;
    Press off(500, 78, 1);
    off.run();
    r = rows();
    CHECK(!off.reached && r.size() == 1 && r[0].why == KILN_UPGRADE_STOCK_OFF);
}
void crafting_stock_that_cannot_be_paid_or_set() {
    reset();
    const auto up = offer(0x21, 1, 78);
    set(guid(1).b, nullptr, &up);
    rolls = true;  // the game would take the payment back at the commit
    Press p(500, 78, 1);
    p.run();
    auto r = rows();
    CHECK(p.back && commits == 0 && !stock.count(500) && r.size() == 1 && r[0].what == KILN_UPGRADE_REFUSED);
    rolls = false;
    set_fails = true;
    Press q(500, 78, 1);
    q.run();
    r = rows();
    CHECK(q.back && commits == 0 && r.size() == 1 && r[0].why == KILN_UPGRADE_STOCK_OFF);
    set_fails = false;
    commit_fake.reset();
    stock[500] = 0;
    Press s(500, 78, 1);
    s.run();
    r = rows();
    CHECK(s.back && commits == 0 && stock[500] == 0 && r.size() == 1 && r[0].what == KILN_UPGRADE_REFUSED);  // what it was before
    CHECK(rollbacks == 3 && !double_finish && bag == 10 && chest == 10);
}
void a_cancelled_commit_does_not_make_stock() {
    reset();
    auto cancel = gf::items::inventoryCommit::before(items_owner(), [](auto& ev) { ev.cancel(); });
    const auto up = offer(0x21, 1, 78);
    set(guid(1).b, nullptr, &up);
    Press(500, 78, 1).run();
    const auto r = rows();
    CHECK(commits == 0 && rollbacks == 1 && stock[500] != 1 && bag == 10 && chest == 10);
    CHECK(r.size() == 1 && r[0].what == KILN_UPGRADE_REFUSED);
    cancel.reset();
    commit_fake.reset();
    commit_fake.emplace(gf::items::inventoryCommit::set_fake([](void*) -> KilnResult { return KILN_GF_ERR_FAULTED; }));
    Press(500, 78, 1).run();
    CHECK(rollbacks == 1 && stock[500] == 1);  // partial commit possible, never refund a second time
}
void no_charge_without_the_rollback_hook() {
    reset();
    gf_test_shim::state().on_subscribe = [](uint32_t id, uint32_t, const char*) -> KilnResult {
        return id == gf::items::inventoryRollback::kStableId ? KILN_ERR_UNAVAILABLE : KILN_OK;
    };
    const auto up = offer(0x21, 1, 78);
    CHECK(set(guid(1).b, nullptr, &up) == KILN_ERR_UNAVAILABLE && !g_any.load());
    CHECK(gf_test_shim::state().tap_subs.empty());
}
void a_paid_upgrade_cannot_be_pushed_out_by_refusals() {
    reset();
    const auto up = offer(0x21, 1, 78);
    set(guid(1).b, nullptr, &up);
    Press(500, 78, 1).run();
    for (size_t i = 0; i < kMaxRows; ++i) Press(500, 99, 2).run();
    const auto r = rows();
    CHECK(!r.empty() && r[0].what == KILN_UPGRADE_STOCK);
}
void competing_buttons() {
    for (const bool bigger_first : {false, true}) {
        reset();
        const auto bigger = offer(0x20, 2, 77), up = offer(0x21, 1, 78);
        CHECK(set(guid(1).b, &bigger, &up) == KILN_OK);
        set_step(75);
        Press first(500, bigger_first ? 77 : 78, bigger_first ? 2 : 1, 9);
        Press second(500, bigger_first ? 78 : 77, bigger_first ? 1 : 2, 10);
        // Both workers have a request before the first one has taken anything.
        Actions::ModifyEvent pending(&first.r, 0);
        on_request(pending);
        CHECK(pending.mayEdit);
        Press early(500, bigger_first ? 78 : 77, bigger_first ? 1 : 2, 10);
        early.run();
        const auto busy = rows();
        CHECK(!early.reached && bag == 10 && chest == 10 && busy.size() == 1 && busy[0].why == 6);
        // Start afresh for the case where the first one has already been paid.
        world_closed();
        first.run();
        CHECK(first.reached && first.spawned == bigger_first && bag == 7 && chest == 3);
        CHECK(rows().size() == 1);  // draining a notice cannot reopen the chest in this step
        second.run();
        const auto r = rows();
        CHECK(!second.reached && !second.spawned && !second.back && !rollbacks && bag == 7 && chest == 3);
        CHECK(r.size() == 1 && r[0].player == 10 && r[0].container == 500 && r[0].what == KILN_UPGRADE_REFUSED && r[0].why == 6);
        // A different chest in the same step is unaffected. The fake leaves the original chest in place for a retry.
        bag = chest = 20;
        Press other(501, 77, 2, 10);
        other.run();
        CHECK(other.spawned);
        set_step(76);
        Press retry(500, bigger_first ? 78 : 77, bigger_first ? 1 : 2, 10);
        retry.run();
        CHECK(retry.reached && retry.spawned == !bigger_first && bag == 14 && chest == 6);
    }
}
void two_players_reaching_payment_at_once() {
    reset();
    const auto up = offer(0x21, 1, 78);
    set(guid(1).b, nullptr, &up);
    Press p(500, 78, 1);
    Actions::ModifyEvent ask(&p.r, 0);
    on_request(ask);
    stock[500] = 1;  // another worker got there just after our check
    auto* payment = new (p.frame + F.tx) Payment{p.ctx, 3, 7};
    p.r.rdi = 1;
    Paid::ModifyEvent paid(&p.r, 0);
    on_paid(paid);
    paid.flush_(&p.r);
    if (!(p.r.rdi & 0xff)) gf::items::inventoryRollback::invoke_for_test(payment);
    const auto r = rows();
    CHECK(commits == 0 && rollbacks == 1 && stock[500] == 1 && r.size() == 1 && r[0].why == KILN_UPGRADE_ALREADY_STOCK);
}
void a_request_that_cannot_be_read_costs_nothing() {
    reset();
    const auto up = offer(0x21, 1, 78);
    set(guid(1).b, nullptr, &up);
    given_storage = nullptr;
    Press p(500, 78, 1);
    p.run();
    CHECK(!p.reached && commits == 0 && rows().empty());
    // without the player's right to build the game refuses, as always
    given_storage = world_mem + kWorldStorage;
    Press q(500, 78, 1);
    q.r.rbx = 0xabcd0000;
    q.run();
    CHECK(!q.reached && rows().empty());
}
void a_players_own_copy_of_the_world() {
    reset();
    const auto bigger = offer(0x20, 2, 77), up = offer(0x21, 1, 78);
    set(guid(1).b, &bigger, &up);
    given_storage = client_mem + kWorldStorage;
    Press p(500, 78, 1), q(500, 77, 2);
    p.run();
    q.run();
    CHECK(!p.reached && commits == 0 && q.spawned && stock.empty());
    given_storage = prediction_mem + kWorldStorage;
    Press local(500, 77, 2);
    local.run();
    CHECK(local.spawned && !commits);
    CHECK(rows().size() == 0);
}
void a_closing_server_world_is_not_client_prediction() {
    for (const bool bigger : {true, false}) {
        reset();
        const auto up = offer(0x20, 2, 77), stock_up = offer(0x21, 1, 78);
        CHECK(set(guid(1).b, &up, &stock_up) == KILN_OK);
        Press closing(500, bigger ? 77 : 78, bigger ? 2 : 1);
        closing.run(true, true);
        CHECK(closing.reached && closing.back && !closing.spawned && rollbacks == 1 && commits == 0);
        CHECK(bag == 10 && chest == 10 && stock.empty() && rows().empty());
        Press stale(500, bigger ? 77 : 78, bigger ? 2 : 1);
        stale.run();
        CHECK(!stale.reached && bag == 10 && chest == 10 && rows().empty());
    }
}
void the_window() {
    reset();
    const auto bigger = offer(0x20, 2, 77), up = offer(0x21, 1, 78);
    set(guid(1).b, &bigger, &up);
    set(guid(3).b, nullptr, nullptr);
    struct Record {
        uint32_t id;
        uint32_t pad;
        const void* info;
    };
    const auto one = guid(1), three = guid(3), six = guid(6);
    uint8_t games[kPartSize] = {9};
    template_answer = games;
    const auto read = [](uint32_t id, const Guid16& t) {
        Record rec{id, 0, t.b};
        return static_cast<const uint8_t*>(offered(&rec, nullptr));
    };
    const uint8_t* part = read(500, one);
    CHECK(part[0] == 0x20 && part[32] == 0x21);
    stock[500] = 1;
    part = read(500, one);
    CHECK(part[0] == 0x20 && part[32] == 0);
    part = read(502, one);  // its neighbour
    CHECK(part[32] == 0x21);
    can_add = false;
    CHECK(read(502, one)[32] == 0);
    hosting = false;  // a joined game: the server says whether it works
    CHECK(read(502, one)[32] == 0x21);
    CHECK(read(503, three)[0] == 0 && read(600, six) == games && offered(nullptr, nullptr) == games);
    drop(guid(1).b);
    CHECK(read(500, one) == games);
    g_next.store(+[](void*, void*) -> void* { throw 1; });
    CHECK(read(600, six) == nullptr);
    g_next.store(nullptr);
    CHECK(read(600, six) == nullptr);
}
void the_world_closes() {
    reset();
    set(guid(1).b, nullptr, nullptr);
    Press(500, 1, 1).run();
    world_closed();
    CHECK(rows().empty());
    for (int i = 0; i < 300; ++i) Press(500, 1, 1).run();
    CHECK(g_rows.size() == kMaxRows);
}
}  // namespace

// ---- what container_upgrade.cpp asks of its neighbours ----
void items_log(int, const char*, ...) {}
const KilnApi* items_api() { return &fake_api; }
KilnOwner items_owner() { return 1; }
uintptr_t items_server_world() { return hosting ? reinterpret_cast<uintptr_t>(world_mem) : 0; }
uint32_t stations_incarnation(KilnEntity) { return 42; }
bool commit_rolls_back(const uint8_t*) { return rolls; }
bool stations_place(KilnEntity, KilnVec3* at, int32_t* base) {
    *at = {1, 2, 3};
    *base = base_here;
    return true;
}
KilnResult basestock_set_placed_stock(uint32_t entity, int32_t value, int32_t* before) {
    if (set_fails) return KILN_ERR_BUFFER_TOO_SMALL;
    if (before) *before = stock.count(entity) ? stock[entity] : -1;
    stock[entity] = value;
    return KILN_OK;
}
bool basestock_is_stock(uint32_t entity, const uint8_t*) { return stock.count(entity) && stock[entity] == 1; }
bool basestock_can_add() { return can_add; }
bool basestock_prepare() { return ++prepared, can_add; }
namespace containers {
bool template_of(uintptr_t, uint32_t entity, Guid16* out) {
    const auto it = placed.find(entity);
    if (it == placed.end()) return false;
    *out = it->second;
    return true;
}
bool templates_known() { return true; }
}  // namespace containers
}  // namespace kitems

int main() {
    using namespace kitems::upgrades;
    using namespace kitems;
    fake_api.size = sizeof fake_api;
    fake_api.side = &side;
    fake_api.world = &fake_world;
    std::setvbuf(stdout, nullptr, _IONBF, 0);
    gf_test_shim::bind();
    the_request_has_to_be_an_offer();
    what_is_refused();
    what_the_window_reads();
    nothing_is_hooked_before_the_first_offer();
    a_hook_that_does_not_go_in_leaves_nothing();
    offers_that_make_no_sense();
    a_bigger_container();
    no_upgrade_at_all();
    crafting_stock();
    crafting_stock_that_cannot_be_paid_or_set();
    a_cancelled_commit_does_not_make_stock();
    no_charge_without_the_rollback_hook();
    a_paid_upgrade_cannot_be_pushed_out_by_refusals();
    competing_buttons();
    two_players_reaching_payment_at_once();
    a_request_that_cannot_be_read_costs_nothing();
    a_players_own_copy_of_the_world();
    a_closing_server_world_is_not_client_prediction();
    the_window();
    the_world_closes();
    fakes.clear();
    gf_test_shim::reset();
    std::printf("container-upgrade-test: %d passed, %d failed\n", passed, failed);
    return failed ? 1 : 0;
}
