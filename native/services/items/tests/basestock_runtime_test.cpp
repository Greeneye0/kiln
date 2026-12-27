// SPDX-License-Identifier: MIT
// Production overlay hook lifecycle on the host, with a fake kiln.hooks table. No game or Wine; C++ exceptions model
// the guarded calls, not Windows SEH. The unused PE loader needs these declarations but never reads an image here.
#include <cstdint>
struct IMAGE_DOS_HEADER { uint16_t e_magic; int32_t e_lfanew; };
struct IMAGE_DATA_DIRECTORY { uint32_t VirtualAddress, Size; };
struct IMAGE_NT_HEADERS64 {
    uint32_t Signature;
    struct { uint16_t Magic; uint32_t NumberOfRvaAndSizes, SizeOfImage; IMAGE_DATA_DIRECTORY DataDirectory[16]; } OptionalHeader;
};
constexpr uint16_t IMAGE_DOS_SIGNATURE = 0x5a4d, IMAGE_NT_OPTIONAL_HDR64_MAGIC = 0x20b;
constexpr uint32_t IMAGE_NT_SIGNATURE = 0x4550, IMAGE_DIRECTORY_ENTRY_EXCEPTION = 3;
inline void* GetModuleHandleW(const wchar_t*) { return nullptr; }
inline unsigned long GetExceptionCode() { return 0; }
#define EXCEPTION_EXECUTE_HANDLER 1
#include "gf_test_shim.h"
#include "../basestock.cpp"

namespace kitems {
void items_log(int32_t, const char*, ...) {}
uintptr_t items_server_world() { return 0; }
uint32_t chest_life = 1;
uint32_t stations_incarnation(KilnEntity) { return chest_life; }
namespace {
int passed = 0, failed = 0, rebuilt = 0;
#define CHECK(x) ((x) ? ++passed : (++failed, std::printf("FAIL line %d: %s\n", __LINE__, #x)))
KilnApi fake_api{};
KilnHooksApi fake_hooks{};
bool refuse_rebuild = false;
gf::ScopedFake g_rebuild_fake;
KilnResult KILN_CALL state(uintptr_t, size_t, uint32_t* out, uint64_t* generation) {
    *out = KILN_CODE_ORIGINAL;
    *generation = 1;
    return KILN_OK;
}
const void* KILN_CALL service(KilnStr name, uint32_t) {
    const std::string_view sv(name.ptr, name.len);
    if (sv == KILN_HOOKS_SERVICE) return &fake_hooks;
    if (sv == KILN_GATE_FUNCTIONS_SERVICE) return gf_test_shim::api();
    return nullptr;
}
std::vector<std::string> wrapped;
int refuse_wrap = 0;  // the nth wrapped call is refused
struct Switch { void* ptr; uint64_t size; };
void* game_kind_says = nullptr;
Switch game_switch{};
void* game_kind(void*, void*) { return game_kind_says; }
void* game_own(void* out, void*, void*) { *static_cast<Switch*>(out) = game_switch; return out; }
KilnResult KILN_CALL wrap_call(KilnOwner, KilnStr name, const KilnHookOrder*, void*, void** original, KilnHandle* out) {
    if (refuse_wrap && static_cast<int>(wrapped.size()) + 1 == refuse_wrap) return KILN_ERR_UNAVAILABLE;
    wrapped.emplace_back(name.ptr, name.len);
    *original = wrapped.back().ends_with("#kindStock") ? reinterpret_cast<void*>(&game_kind) : reinterpret_cast<void*>(&game_own);
    *out = 77;
    return KILN_OK;
}
void reset() {
    g_rebuild_sub = 0;
    g_deposit_sub = 0;
    g_rebuild_fake.reset();
    gf_test_shim::reset();
    static KilnGateFunctionsApi functions = *gf_test_shim::api();
    functions.wrap_call = &wrap_call;
    kiln::gate::functions::bind(&functions);
    gf_test_shim::set_addr(gf::stations::rebuildBaseStock::kStableId, 0x1000);
    gf_test_shim::set_addr(gf::stations::addToBaseStock::kStableId, 0x2000);
    gf_test_shim::set_tap_addr(gf::items::areaDeposit::kStableId, gf::items::areaDeposit::tap_areaDepositStockRet::kTapIndex, 0x4000);
    g_rebuild_fake = gf::stations::rebuildBaseStock::set_fake([](void*, void*) -> gf::CallResult<void> {
        ++rebuilt;
        return {KILN_OK};
    });
    gf_test_shim::state().on_subscribe = [](uint32_t func_id, uint32_t, const char*) -> KilnResult {
        if (refuse_rebuild && func_id == gf::stations::rebuildBaseStock::kStableId) return KILN_ERR_UNAVAILABLE;
        return KILN_OK;
    };
    rebuilt = 0;
    refuse_rebuild = false;
    g_worlds[0] = World{};
    g_worlds[1] = World{};
    g_values.clear();
    g_remote.clear();
    g_placed.clear();
    g_remote_placed.clear();
    g_any_deposit.store(false);
    g_reads_feat = true;
    g_reads_on.store(false);
    g_reads_failed.store(false);
    g_record_id = 0x10;
    wrapped.clear();
    refuse_wrap = 0;
    g_feat = g_guard_feat = true;
    g_off.store(false);
    g_guard_off.store(false);
    g_guard_said.store(false);
    g_hooks_on.store(false);
    g_guard_on.store(false);
    g_armed.store(false);
    g_marks_any.store(false);
    g_status.store(KILN_BASESTOCK_READY);
    L.rebuild = 0x1000; L.add = 0x2000; L.stock_fn = 0x3000; L.deposit_ret = 0x4000;
    L.rebuild_size = L.add_size = L.stock_size = 0x200;
    L.view = 0x60; L.view_count = 0x68;
    L.deposit = CallRange{0x4000 - 0x60, 0x9d};  // [stations/AreaDepositStockCall, AreaDepositStockEnd): sigdb since pr-s5-hooks
}
void tracked_world(int kind, uintptr_t storage) {
    auto& w = g_worlds[kind];
    w.world = w.storage = storage;
    w.nmarks = 1;
    w.marks[0] = Mark{storage + 0x100, 1, 2};
    marks_changed();
}
void stand_down_retires_after_both_rebuilds() {
    reset();
    CHECK(install() && g_rebuild_sub && g_deposit_sub);
    tracked_world(0, 0x5000);
    tracked_world(1, 0x6000);
    stand_down("test foreign code", "test stand-down");
    CHECK(g_status.load() == KILN_BASESTOCK_STOOD_DOWN && g_rebuild_sub && g_deposit_sub);
    gf::stations::rebuildBaseStock::invoke_for_test(nullptr, reinterpret_cast<void*>(0x5000));
    CHECK(rebuilt == 1 && g_worlds[0].nmarks == 0 && g_worlds[1].nmarks == 1);
    CHECK(g_deposit_sub && gf_test_shim::state().unsubscribed.empty());  // the other world still has unsafe entries
    gf::stations::rebuildBaseStock::invoke_for_test(nullptr, reinterpret_cast<void*>(0x6000));
    CHECK(rebuilt == 2 && !g_marks_any.load());
    CHECK(!g_rebuild_sub && !g_deposit_sub && !g_hooks_on.load() && !g_guard_on.load());
    CHECK(gf_test_shim::state().unsubscribed.size() == 2);
}
void stopped_world_retires_without_another_frame() {
    reset();
    CHECK(install());
    tracked_world(0, 0x5000);
    stand_down("test fault", "test fault");
    world_closed(0);
    CHECK(!g_marks_any.load() && !g_rebuild_sub && !g_deposit_sub);
}
void guard_only_failure_retires_only_the_guard() {
    reset();
    CHECK(install());
    const KilnHandle dep_h = g_deposit_sub;
    tracked_world(0, 0x5000);
    guard_off("test guard failure");
    CHECK(g_rebuild_sub && g_deposit_sub);  // the current frame still needs its cut
    gf::stations::rebuildBaseStock::invoke_for_test(nullptr, reinterpret_cast<void*>(0x5000));
    CHECK(g_rebuild_sub && !g_deposit_sub && g_hooks_on.load() && !g_guard_on.load());
    CHECK(g_status.load() == KILN_BASESTOCK_REMOVALS_ONLY && gf_test_shim::state().unsubscribed == std::vector<KilnHandle>{dep_h});
}
void stand_down_without_tails_retires_at_pre() {
    reset();
    CHECK(install());
    stand_down("test fault before appending", "test fault");
    world_pre(0, 0);
    CHECK(!g_rebuild_sub && !g_deposit_sub);
}
void refused_rebuild_leaves_no_guard() {
    reset();
    refuse_rebuild = true;
    CHECK(!install());
    CHECK(!g_rebuild_sub && !g_deposit_sub && !g_hooks_on.load() && !g_guard_on.load());
    CHECK(g_status.load() == KILN_BASESTOCK_STOOD_DOWN && gf_test_shim::state().unsubscribed.size() == 1);
    // the one handle taken back is the deposit guard's (the only tap subscribed; the rebuild's was refused)
    CHECK(gf_test_shim::state().tap_sub_attempts == 1 && gf_test_shim::state().entry_sub_attempts == 1 &&
          gf_test_shim::tap_sub_count(gf::items::areaDeposit::kStableId, gf::items::areaDeposit::tap_areaDepositStockRet::kTapIndex) == 0 &&
          gf_test_shim::entry_sub_count(gf::stations::rebuildBaseStock::kStableId) == 0);
}
void both_bounded_remote_lists_are_kept_whole() {
    reset();
    std::vector<basestock::Guid> add(kMaxListGuids), remove(kMaxListGuids);
    for (uint32_t i = 0; i < kMaxListGuids; ++i) {
        const uint32_t a = i + 1, r = i + 1 + kMaxListGuids;
        std::memcpy(add[i].b, &a, sizeof a);
        std::memcpy(remove[i].b, &r, sizeof r);
    }
    CHECK(basestock_set_remote(reinterpret_cast<const uint8_t*>(add.data()), kMaxListGuids,
                               reinterpret_cast<const uint8_t*>(remove.data()), kMaxListGuids) == KILN_OK);
    CHECK(g_remote.size() == 2 * kMaxListGuids);
    CHECK(g_remote.list() == remote_values(add, remove, nullptr));
    CHECK(basestock_set_remote(nullptr, 1, nullptr, 0) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(basestock_set_remote(nullptr, kMaxListGuids + 1, nullptr, 0) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(basestock_set_remote(nullptr, 0, nullptr, 0) == KILN_OK && g_remote.size() == 0);
}
void guard_keeps_the_right_prefix() {
    reset();
    tracked_world(0, 0x5000);
    tracked_world(1, 0x6000);
    uint8_t frame[0x80] = {};
    wr<uint64_t>(frame, L.view, 0x6100);
    wr<uint64_t>(frame, L.view_count, 2);
    KilnRegisters r{};
    r.rbp = reinterpret_cast<uintptr_t>(frame);
    on_deposit(gf::items::areaDeposit::tap_areaDepositStockRet::Event::from_regs_(&r, 0));
    CHECK(rd<uint64_t>(frame, L.view_count) == 1);
    CHECK(rd<uint64_t>(frame, L.view) == 0x6100);
}
// One placed container's area deposit setting (since 1.0): the two reads of the deposit's loop.
void placed_deposits_answer_the_two_reads() {
    reset();
    uint8_t rec[0x20] = {}, other[0x20] = {};
    wr<uint32_t>(rec, 0x10, 500);
    wr<uint32_t>(other, 0x10, 501);
    // crafting stock alone puts nothing on the deposit
    CHECK(basestock_set_placed(500, 1, -1) == KILN_OK && wrapped.empty() && !g_reads_on.load() && basestock_placed_deposit(500) == -1);
    CHECK(basestock_set_placed(500, 1, 1) == KILN_OK && g_reads_on.load());
    CHECK((wrapped == std::vector<std::string>{"items.areaDeposit#ownSwitch", "items.areaDeposit#kindStock"}));
    CHECK(basestock_placed_deposit(500) == 1 && basestock_placed_deposit(501) == -1);
    uint8_t on[1] = {1}, off[1] = {0};
    const auto kind = [](void* r) { return *static_cast<const uint8_t*>(kind_stock(r, nullptr)); };
    game_kind_says = nullptr;  // an ordinary chest: the game would read through this
    CHECK(kind(rec) == 1 && kind(other) == 0);
    game_kind_says = off;
    CHECK(kind(rec) == 1 && kind(other) == 0);
    game_kind_says = on;
    CHECK(basestock_set_placed(500, -1, 0) == KILN_OK && kind(rec) == 0 && kind(other) == 1);
    // the switch: the container's own as it stands, none set where it has none
    Switch out{};
    game_switch = {};
    CHECK(own_switch(&out, rec, nullptr) == &out && out.ptr && out.size == 2 && !static_cast<uint8_t*>(out.ptr)[0]);
    uint8_t player[2] = {1, 0};
    game_switch = {player, 2};
    own_switch(&out, rec, nullptr);
    CHECK(out.ptr == player);
    game_switch = {player, 1};
    auto* safe = static_cast<PtrSize*>(own_switch(&out, rec, nullptr));
    CHECK(safe && safe->size >= 2 && safe->ptr && static_cast<uint8_t*>(safe->ptr)[0] && !static_cast<uint8_t*>(safe->ptr)[1]);
    g_switch_next.store(+[](void*, void*, void*) -> void* { return nullptr; });
    safe = static_cast<PtrSize*>(own_switch(&out, rec, nullptr));
    CHECK(safe && safe->ptr && safe->size >= 2 && static_cast<uint8_t*>(safe->ptr)[0] && !static_cast<uint8_t*>(safe->ptr)[1]);
    g_switch_next.store(+[](void*, void*, void*) -> void* { throw 1; });
    safe = static_cast<PtrSize*>(own_switch(&out, rec, nullptr));
    CHECK(safe && safe->ptr && safe->size >= 2 && static_cast<uint8_t*>(safe->ptr)[0] && !static_cast<uint8_t*>(safe->ptr)[1]);
    g_kind_next.store(+[](void*, void*) -> void* { throw 1; });
    CHECK(kind(other) == 0);
    g_kind_next.store(&game_kind);
    g_switch_next.store(&game_own);
    // a second value hooks nothing again; the world's end takes the values, and the reads give the game's answer
    CHECK(basestock_set_placed(501, 1, 1) == KILN_OK && wrapped.size() == 2);
    ++chest_life;
    CHECK(basestock_placed_deposit(501) == -1 && kind(rec) == 1);
    int32_t previous = 0;
    CHECK(basestock_set_placed_stock(501, 1, &previous) == KILN_OK && previous == -1 && basestock_placed_deposit(501) == -1);
    basestock_server_closed();
    CHECK(basestock_placed_deposit(501) == -1 && !g_any_deposit.load() && g_placed.all().empty() && kind(other) == 1);
}
void placed_deposits_without_the_reads() {
    reset();
    refuse_wrap = 2;
    uint32_t deposits = 9;
    char why[32];
    CHECK(basestock_placed_status(why, sizeof why, &deposits) == KILN_BASESTOCK_READY && deposits == 1);
    CHECK(basestock_set_placed(500, 1, 1) == KILN_ERR_UNAVAILABLE && !g_reads_on.load() && g_placed.all().empty());
    basestock_placed_status(why, sizeof why, &deposits);
    CHECK(deposits == 0 && wrapped.size() == 1);
    CHECK(!g_any_deposit.load() && basestock_placed_deposit(500) == -1);
    CHECK(basestock_set_placed(500, 1, 0) == KILN_ERR_UNAVAILABLE && wrapped.size() == 1);  // not tried again
    CHECK(basestock_set_placed(500, 1, -1) == KILN_OK);  // crafting stock alone still works
    g_status.store(KILN_BASESTOCK_REMOVALS_ONLY);
    CHECK(basestock_set_placed(501, 1, -1) == KILN_ERR_UNAVAILABLE && basestock_set_placed(501, 0, -1) == KILN_OK);
    g_status.store(KILN_BASESTOCK_STOOD_DOWN);
    CHECK(basestock_set_placed(501, 1, -1) == KILN_ERR_UNAVAILABLE);
}
void a_joined_client_takes_the_servers_placed_containers() {
    reset();
    const uint32_t add[] = {500, 501, 0}, remove[] = {502, 501};
    CHECK(basestock_set_remote_placed(add, 3, remove, 2) == KILN_OK);
    CHECK(g_remote_placed.all().size() == 3 && g_remote_placed.all().at(500).stock == 1 && g_remote_placed.all().at(501).stock == 0);
    const uint64_t v = g_remote_placed.version();
    CHECK(basestock_set_remote_placed(add, 3, remove, 2) == KILN_OK && g_remote_placed.version() == v);
    CHECK(basestock_set_remote_placed(add, 1, nullptr, 0) == KILN_OK && g_remote_placed.all().size() == 1);
    CHECK(g_placed.all().empty() && basestock_set_remote_placed(nullptr, 1, nullptr, 0) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(basestock_set_remote_placed(add, 1, add, kMaxPlaced) == KILN_ERR_INVALID_ARGUMENT);
    // what the server's world lists, for its clients
    g_worlds[0].sets.add_entities = {500, 501};
    g_worlds[0].sets.remove_entities = {7};
    uint32_t a[2] = {}, r[1] = {}, an = 0, rn = 0;
    CHECK(basestock_placed_lists(a, 1, &an, r, 1, &rn) == KILN_ERR_BUFFER_TOO_SMALL && an == 2 && rn == 1);
    CHECK(basestock_placed_lists(a, 2, &an, r, 1, &rn) == KILN_OK && a[1] == 501 && r[0] == 7);
    CHECK(basestock_set_remote_placed(nullptr, 0, nullptr, 0) == KILN_OK && g_remote_placed.all().empty());
}
}  // namespace
}  // namespace kitems
int main() {
    using namespace kitems;
    fake_hooks.header = {sizeof fake_hooks, 2};
    fake_hooks.code_state = &state;
    fake_api.size = sizeof fake_api;
    fake_api.service = &service;
    g_api = &fake_api;
    std::setvbuf(stdout, nullptr, _IONBF, 0);
    gf_test_shim::bind();
    placed_deposits_answer_the_two_reads();
    placed_deposits_without_the_reads();
    a_joined_client_takes_the_servers_placed_containers();
    both_bounded_remote_lists_are_kept_whole();
    guard_keeps_the_right_prefix();
    stand_down_retires_after_both_rebuilds();
    stopped_world_retires_without_another_frame();
    guard_only_failure_retires_only_the_guard();
    stand_down_without_tails_retires_at_pre();
    refused_rebuild_leaves_no_guard();
    g_rebuild_sub = 0;
    g_deposit_sub = 0;
    g_rebuild_fake.reset();
    gf_test_shim::reset();
    std::printf("basestock-runtime-test: %d passed, %d failed\n", passed, failed);
    return failed ? 1 : 0;
}
