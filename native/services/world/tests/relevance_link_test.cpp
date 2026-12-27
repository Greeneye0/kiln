// SPDX-License-Identifier: MIT
// Kiln's links on the game's two distance tests (relevance_range.cpp) under Wine, no game: the real kiln.hooks, the real
// kiln.gate.functions with its catalog, and stand-ins for RelevanceScalar, RelevanceAvx2 and ObserverList in this exe.
// The file under test is included, so the test publishes snapshots itself (the walk that makes them has its own test:
// relevance_range_test.cpp). hooks_gate_test.cpp gives the harness.
//  - a call through the link: all five arguments, the answer, the registers and the stack a caller expects back;
//  - an entity with a range of its own: both functions, against the formula in relevance_range_core.h;
//  - an exception out of the game's test passes through; a fault in Kiln's part leaves the game's answer and turns the
//    feature off;
//  - beside another mod's raw, structured and mid hooks and another Kiln service's listeners, in both orders, and when
//    either one goes;
//  - a link that can't be set, and an address missing on a build: not available, nothing left in;
//  - workers calling while ranges come and go and links go in and out;
//  - what one call costs: without Kiln, through the link, and with the gameFunctions listeners it replaces.
//   native/services/world/tests/test-relevance-link-wine.sh
#define KILN_RELEVANCE_TEST_HOOKS
#define main hooks_gate_test_main
#include "../../../core/tests/hooks_gate_test.cpp"
#undef main

#include <new>
#include <random>

#include "../relevance_range.cpp"
#include "services/game_functions_link.h"

// Every allocation of this thread is counted: a call through the link makes none.
namespace {
thread_local uint64_t t_allocations = 0;
}
void* operator new(size_t n) {
    ++t_allocations;
    if (void* p = std::malloc(n ? n : 1)) return p;
    throw std::bad_alloc();
}
void operator delete(void* p) noexcept { std::free(p); }
void operator delete(void* p, size_t) noexcept { std::free(p); }

// ---- the rest of kiln.world ------------------------------------------------------------------------------------------
namespace kw {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
std::atomic<uintptr_t> g_world{0};
Layout L;
bool game_in_slice() { return false; }
void logf(int, const char* fmt, ...) {
    char b[1024];
    va_list a;
    va_start(a, fmt);
    std::vsnprintf(b, sizeof b, fmt, a);
    va_end(a);
    std::lock_guard lock(g_log_mutex);
    g_lines.push_back(b);
}
}  // namespace kw

namespace {

namespace world_gf = kiln::gate::functions::world;

// ---- the game ----------------------------------------------------------------------------------------------------------
enum Act : uint8_t { kPlain = 0, kThrow = 1, kFault = 2, kNoMasks = 3 };
struct Track {  // EntityTrack: the id at +0, the flags at +0x0d; the rest is this test's
    uint32_t id = 0;
    uint8_t pad[9]{};
    uint8_t flags = 0;
    uint8_t act = kPlain;
    uint8_t pad2 = 0;
    uint16_t answer = 0;  // what the game's test finds
    uint16_t pad3 = 0;
};
static_assert(offsetof(Track, flags) == 0x0d);
struct Masks {  // RelMasks: now, before, prediction; the rest is this test's
    uint16_t cur = 0xffff, prev = 0xffff, pred = 0xffff, pad = 0;
    uint32_t calls = 0, which = 9;
    const void* seen[5]{};
};
struct Observers {
    alignas(16) uint8_t bytes[0x220]{};
};
struct Position {
    int32_t x = 0, y = 0, z = 0, w = 0;
};

inline void game_test(uint32_t which, const void* track, void* masks, const void* position, const void* thresholds,
                      const void* observers) {
    const auto* t = static_cast<const Track*>(track);
    if (t->act == kThrow) throw 4711;
    if (t->act == kFault) *reinterpret_cast<volatile int*>(uintptr_t{0x10}) = 1;
    if (t->act == kNoMasks) return;
    auto* m = static_cast<Masks*>(masks);
    m->prev = m->cur;
    m->cur = (t->flags & 1) ? uint16_t{0} : t->answer;
    m->pred = static_cast<uint16_t>(t->answer ^ 0x5a5a);
    ++m->calls;
    m->which = which;
    m->seen[0] = track, m->seen[1] = masks, m->seen[2] = position, m->seen[3] = thresholds, m->seen[4] = observers;
}
__declspec(noinline) void game_scalar(const void* t, void* m, const void* p, const void* h, const void* o) {
    game_test(0, t, m, p, h, o);
}
__declspec(noinline) void game_avx2(const void* t, void* m, const void* p, const void* h, const void* o) {
    game_test(1, t, m, p, h, o);
}
volatile uint64_t g_observer_lists = 0;
__declspec(noinline) void* game_observer_list(void* storage, void* a, void* b) {
    g_observer_lists = g_observer_lists + 1;
    return reinterpret_cast<void*>(reinterpret_cast<uintptr_t>(storage) ^ reinterpret_cast<uintptr_t>(a) ^
                                   reinterpret_cast<uintptr_t>(b));
}
using Fn = kw::DistanceTest;
const volatile Fn g_game[2] = {&game_scalar, &game_avx2};
Fn game(uint32_t which) { return g_game[which]; }
uintptr_t at(uint32_t which) { return reinterpret_cast<uintptr_t>(game(which)); }
const char* name_of(uint32_t which) { return which ? "RelevanceAvx2" : "RelevanceScalar"; }

// ---- a caller that keeps something in every register it may keep, and on the stack behind the fifth argument -------
struct Kept {
    uint64_t gpr[8];      // rbx rbp rsi rdi r12 r13 r14 r15
    uint64_t xmm[20];     // xmm6 .. xmm15
    uint64_t stack[5];    // the fifth argument, then the caller's own four
};
extern "C" {
alignas(16) extern const uint64_t rl_keep[28];
alignas(16) const uint64_t rl_keep[28] = {
    0xb0b0000000000001, 0xb0b0000000000002, 0xb0b0000000000003, 0xb0b0000000000004, 0xb0b0000000000005, 0xb0b0000000000006,
    0xb0b0000000000007, 0xb0b0000000000008, 0xf0f0000000000601, 0xf0f0000000000602, 0xf0f0000000000701, 0xf0f0000000000702,
    0xf0f0000000000801, 0xf0f0000000000802, 0xf0f0000000000901, 0xf0f0000000000902, 0xf0f0000000001001, 0xf0f0000000001002,
    0xf0f0000000001101, 0xf0f0000000001102, 0xf0f0000000001201, 0xf0f0000000001202, 0xf0f0000000001301, 0xf0f0000000001302,
    0xf0f0000000001401, 0xf0f0000000001402, 0xf0f0000000001501, 0xf0f0000000001502};
void rl_call(void* fn, const void* const args[5], Kept* out);
}
__asm__(
    ".intel_syntax noprefix\n"
    ".text\n"
    ".balign 32, 0xCC\n"
    ".globl rl_call\n.def rl_call; .scl 2; .type 32; .endef\n"
    "rl_call:\n"
    "  push rbx\n  push rbp\n  push rsi\n  push rdi\n  push r12\n  push r13\n  push r14\n  push r15\n"
    "  sub rsp, 0x148\n"
    "  movups [rsp+0x50], xmm6\n  movups [rsp+0x60], xmm7\n  movups [rsp+0x70], xmm8\n  movups [rsp+0x80], xmm9\n"
    "  movups [rsp+0x90], xmm10\n  movups [rsp+0xa0], xmm11\n  movups [rsp+0xb0], xmm12\n  movups [rsp+0xc0], xmm13\n"
    "  movups [rsp+0xd0], xmm14\n  movups [rsp+0xe0], xmm15\n"
    "  mov [rsp+0xf0], r8\n"
    "  mov r11, rcx\n"
    "  mov r10, rdx\n"
    "  mov rax, [r10+0x20]\n  mov [rsp+0x20], rax\n"
    "  mov rax, 0x5afe000000000001\n  mov [rsp+0x28], rax\n"
    "  inc rax\n  mov [rsp+0x30], rax\n  inc rax\n  mov [rsp+0x38], rax\n  inc rax\n  mov [rsp+0x40], rax\n"
    "  lea rax, [rip+rl_keep]\n"
    "  mov rbx, [rax]\n  mov rbp, [rax+0x08]\n  mov rsi, [rax+0x10]\n  mov rdi, [rax+0x18]\n"
    "  mov r12, [rax+0x20]\n  mov r13, [rax+0x28]\n  mov r14, [rax+0x30]\n  mov r15, [rax+0x38]\n"
    "  movups xmm6, [rax+0x40]\n  movups xmm7, [rax+0x50]\n  movups xmm8, [rax+0x60]\n  movups xmm9, [rax+0x70]\n"
    "  movups xmm10, [rax+0x80]\n  movups xmm11, [rax+0x90]\n  movups xmm12, [rax+0xa0]\n  movups xmm13, [rax+0xb0]\n"
    "  movups xmm14, [rax+0xc0]\n  movups xmm15, [rax+0xd0]\n"
    "  mov rcx, [r10]\n  mov rdx, [r10+0x08]\n  mov r8, [r10+0x10]\n  mov r9, [r10+0x18]\n"
    "  call r11\n"
    "  mov rax, [rsp+0xf0]\n"
    "  mov [rax], rbx\n  mov [rax+0x08], rbp\n  mov [rax+0x10], rsi\n  mov [rax+0x18], rdi\n"
    "  mov [rax+0x20], r12\n  mov [rax+0x28], r13\n  mov [rax+0x30], r14\n  mov [rax+0x38], r15\n"
    "  movups [rax+0x40], xmm6\n  movups [rax+0x50], xmm7\n  movups [rax+0x60], xmm8\n  movups [rax+0x70], xmm9\n"
    "  movups [rax+0x80], xmm10\n  movups [rax+0x90], xmm11\n  movups [rax+0xa0], xmm12\n  movups [rax+0xb0], xmm13\n"
    "  movups [rax+0xc0], xmm14\n  movups [rax+0xd0], xmm15\n"
    "  mov rcx, [rsp+0x20]\n  mov [rax+0xe0], rcx\n  mov rcx, [rsp+0x28]\n  mov [rax+0xe8], rcx\n"
    "  mov rcx, [rsp+0x30]\n  mov [rax+0xf0], rcx\n  mov rcx, [rsp+0x38]\n  mov [rax+0xf8], rcx\n"
    "  mov rcx, [rsp+0x40]\n  mov [rax+0x100], rcx\n"
    "  movups xmm6, [rsp+0x50]\n  movups xmm7, [rsp+0x60]\n  movups xmm8, [rsp+0x70]\n  movups xmm9, [rsp+0x80]\n"
    "  movups xmm10, [rsp+0x90]\n  movups xmm11, [rsp+0xa0]\n  movups xmm12, [rsp+0xb0]\n  movups xmm13, [rsp+0xc0]\n"
    "  movups xmm14, [rsp+0xd0]\n  movups xmm15, [rsp+0xe0]\n"
    "  add rsp, 0x148\n"
    "  pop r15\n  pop r14\n  pop r13\n  pop r12\n  pop rdi\n  pop rsi\n  pop rbp\n  pop rbx\n"
    "  ret\n"
    "  .balign 32, 0xCC\n"
    ".att_syntax prefix\n");
static_assert(sizeof(Kept) == 0x108);

// ---- one world: one player at the origin, slot 0 ----------------------------------------------------------------------
Observers g_obs, g_other_obs;  // the server's, and a list of another world in the same process
Position g_pos;
int32_t g_thresholds[64]{};

void set_player(Observers& o, float factor) {
    std::memset(o.bytes, 0, sizeof o.bytes);
    uint8_t* e = o.bytes + kw::g_lay.observers_entries;
    const float normal = 100.0f * factor;
    std::memcpy(e + kw::g_lay.observer_normal_radius, &normal, 4);
    o.bytes[kw::g_lay.observers_count] = 1;
}

// The answer for an entity with a range: the core's formula over what the game's test wrote.
uint16_t with_range(const Track& t, uint16_t before, const Position& p, const Observers& o, float range) {
    Masks m;
    m.cur = (t.flags & 1) ? uint16_t{0} : t.answer;
    kw_rel::apply_custom_range(before, reinterpret_cast<uint8_t*>(&m), t.flags, &p.x, o.bytes, kw::g_lay, range);
    return m.cur;
}

void publish(std::initializer_list<kw_rel::EntityRange> items) {
    const std::vector<kw_rel::EntityRange> v(items);
    kw::g_snap.publish(reinterpret_cast<uintptr_t>(&g_obs), v.data(), v.size());
}

struct Called {
    bool args = false, kept = false, stack = false;
    Masks m;
};
Called call(uint32_t which, const Track& t, uint16_t before, const Position& p, const Observers& o) {
    Called c;
    c.m.cur = before;
    const void* args[5] = {&t, &c.m, &p, g_thresholds, &o};
    Kept k{};
    rl_call(reinterpret_cast<void*>(game(which)), args, &k);
    c.args = c.m.calls == 1 && c.m.which == which && std::memcmp(c.m.seen, args, sizeof args) == 0;
    c.kept = std::memcmp(k.gpr, rl_keep, sizeof rl_keep) == 0;
    c.stack = k.stack[0] == reinterpret_cast<uint64_t>(&o);
    for (uint64_t i = 1; i < 5; ++i) c.stack = c.stack && k.stack[i] == 0x5afe000000000000ull + i;
    return c;
}

// Many random calls of both functions: true if each reached the game's test once with its five arguments, came back with
// the caller's registers and stack, and had the right answer (a range counts only if `ranges`).
bool calls_are_right(bool ranges, std::string* detail, uint32_t n = 4000) {
    std::mt19937 rng(20261226);
    uint32_t ranged = 0;
    for (uint32_t i = 0; i < n; ++i) {
        const uint32_t which = i & 1;
        Track t;
        t.id = rng() % 4 == 0 ? 1000 + rng() % 2 : 1 + rng() % 900;
        t.flags = rng() % 8 == 0 ? 1 : 0;
        t.answer = static_cast<uint16_t>(rng());
        const Position p{static_cast<int32_t>(rng() % 700) - 350, static_cast<int32_t>(rng() % 90), static_cast<int32_t>(rng() % 90)};
        const uint16_t before = static_cast<uint16_t>(rng());
        const bool server = rng() % 8 != 0;
        const Called c = call(which, t, before, p, server ? g_obs : g_other_obs);
        uint16_t want = (t.flags & 1) ? uint16_t{0} : t.answer;
        const float range = t.id == 1000 ? 150.0f : t.id == 1001 ? 300.0f : 0.0f;
        if (ranges && server && range > 0) want = with_range(t, before, p, g_obs, range), ++ranged;
        if (c.args && c.kept && c.stack && c.m.cur == want && c.m.prev == before &&
            c.m.pred == static_cast<uint16_t>(t.answer ^ 0x5a5a))
            continue;
        char b[200];
        std::snprintf(b, sizeof b, "call %u of %s, entity %u: args %d registers %d stack %d answer %04x, not %04x", i, name_of(which),
                      t.id, c.args, c.kept, c.stack, c.m.cur, want);
        *detail = b;
        return false;
    }
    *detail = std::to_string(n) + " calls, " + std::to_string(ranged) + " with a range";
    return !ranges || ranged > n / 10;
}

// ---- the host ----------------------------------------------------------------------------------------------------------
struct Row {
    uint32_t state = 99, reason = 99;
    std::string text;
} g_row;
KilnCapsApi g_caps{};
KilnApi g_kiln{};
KilnHooksApi g_refusing{};       // kiln.hooks, but raw_detour refuses the address in g_refuse
uintptr_t g_refuse = 0;
bool g_use_refusing = false;
bool g_no_avx2_address = false;  // a build where one address is missing

bool sv_is(KilnStr s, std::string_view v) { return std::string_view(s.ptr, s.len) == v; }
const void* KILN_CALL host_service(KilnStr name, uint32_t) {
    if (sv_is(name, KILN_HOOKS_SERVICE)) return g_use_refusing ? &g_refusing : H;
    if (sv_is(name, KILN_CAPS_SERVICE)) return &g_caps;
    return nullptr;
}
KilnResult KILN_CALL host_constant(KilnStr name, int64_t* out) {
    static const std::map<std::string, int64_t> k = {
        {"world/track.flags", 0x0d},          {"world/relmasks.pred_inv", 0x04},
        {"world/observers.count", 0x204},     {"world/observers.entries", 0x04},
        {"world/observer.slot", 0x14},        {"world/observer.pos_z", 0x08},
        {"world/observer.hot_x", 0x0c},       {"world/observer.hot_z", 0x10},
        {"world/observer.stride", 0x20},      {"world/observer.normal_radius", 0x18},
        {"spawn/registry.template_map", 0x100}, {"spawn/registry.template_map_cap", 0x108},
        {"spawn/registry.template_map_values", 0x118}, {"spawn/record.template", 0x40}};
    const auto it = k.find(std::string(name.ptr, name.len));
    if (it == k.end()) return KILN_ERR_NOT_FOUND;
    *out = it->second;
    return KILN_OK;
}

kiln::gate::GameFunctionsEnv function_env() {
    using namespace kiln::hooks;
    kiln::gate::GameFunctionsEnv env{};
    env.side = KILN_SIDE_SERVER;
    env.image_base = kiln::image().base;
    env.image_size = kiln::image().size;
    env.resolve_symbol = [](void*, std::string_view name, uintptr_t* out) -> bool {
        if (name == "world/ObserverList") return *out = reinterpret_cast<uintptr_t>(&game_observer_list), true;
        if (name == "world/RelevanceScalar") return *out = at(0), true;
        if (name == "world/RelevanceAvx2" && !g_no_avx2_address) return *out = at(1), true;
        return false;
    };
    env.owner_name = [](void*, KilnOwner o) { return kiln::reg::owner_name(o); };
    env.owner_alive = [](void*, KilnOwner o) { return o == 0 || kiln::reg::owner_alive(o); };
    env.owner_is_advanced_mod = [](void*, KilnOwner o) { return o && !kiln::reg::owner_name(o).starts_with("kiln."); };
    env.install_entry_hook = [](void*, uint32_t i, uintptr_t target, uint32_t nstack, uint32_t sret, bool, KilnTypedFn tramp,
                                void* user, KilnHandle* out) -> KilnResult {
        // the harness's registry has no owner 0, which the real link belongs to
        static const KilnOwner owner = kiln::reg::owner_create("kiln.gate.functions");
        return chain::install_typed(owner, target,
                                    kiln::gate::game_functions::entry_link_order(kiln::gate::functions_schema::kFunctions[i]), nstack,
                                    tramp, user, out, sret, nullptr, /*multiplexed=*/true);
    };
    env.call_original_frame = [](void*, KilnCallFrame* f) -> KilnResult { return chain::call_original_frame(f); };
    env.caller_of = [](void*, KilnHandle l) -> uintptr_t { return chain::caller_of(l); };
    env.link_slot = [](void*, KilnHandle l) -> uint32_t { return chain::target_slot_of(l); };
    env.caller_at_slot = [](void*, uint32_t s) -> uintptr_t { return chain::caller_at_slot(s); };
    env.entry_continuation = [](void*, KilnHandle l) -> uintptr_t { return chain::continuation_of(l); };
    env.exchange_caller = [](void*, KilnHandle l, uintptr_t c) -> uintptr_t { return chain::exchange_caller(l, c); };
    env.continuation_has_links = [](void*, KilnHandle l) -> bool { return chain::continuation_has_links(l); };
    env.call_with_frame = [](void*, uintptr_t target, KilnCallFrame* f, uint32_t nstack) -> bool {
        return seh::call_gf_frame(reinterpret_cast<void*>(target), f, nstack);
    };
    env.guarded_invoke_sub = [](void*, KilnGameFuncFn fn, KilnGameFuncCall* c, void* user, volatile const bool* in_orig) -> bool {
        return seh::call_gf_sub(fn, c, user, in_orig);
    };
    env.guarded_invoke_tap = [](void*, KilnGameTapFn fn, KilnRegisters* r, uintptr_t c, void* user) -> bool {
        return seh::call_gf_tap(fn, r, c, user);
    };
    return env;
}

uint32_t listeners_on(uint32_t stable_id) {
    KilnGameFuncInfo i{};
    i.size = sizeof i;
    if (kiln::gate::functions::bound()->info(stable_id, &i) != KILN_OK) return 99;
    return i.subscriber_count;
}
size_t links_on(uint32_t which) { return kiln::hooks::chain::chain_of(at(which)).size(); }
KilnWorldRelevanceStatus status() {
    KilnWorldRelevanceStatus s{};
    s.size = sizeof s;
    kw::kRelevanceTable.status(&s);
    return s;
}
const uint8_t kGuid[16] = {1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16};
KilnOwner g_mod = 0;  // the mod that sets ranges
KilnResult set_range(float m) { return kw::kRelevanceTable.set_template(g_mod, kGuid, m); }
void two_creatures() { publish({{1000, 150.0f}, {1001, 300.0f}}); }

// what a restart of the server does to the feature
void as_after_a_restart() {
    kw::g_faulted.store(false);
    kw::g_fault_why.store(nullptr);
    kw::g_unhook_due.store(false);
    kw::g_row_dirty.store(false);
}

// ---- tests ------------------------------------------------------------------------------------------------------------
void test_without_a_range() {
    std::string d;
    check(calls_are_right(false, &d), "without a range: the stand-ins and the caller of this test work", d);
    check(links_on(0) == 0 && links_on(1) == 0 && !status().hooked, "without a range: nothing of Kiln is on the two functions");
}

void test_address_missing() {
    uint8_t before[2][16], after[2][16];
    for (uint32_t w = 0; w < 2; ++w) std::memcpy(before[w], reinterpret_cast<const void*>(at(w)), 16);
    g_no_avx2_address = true;
    kiln::gate::GameFunctionsCore core(function_env());
    kiln::gate::functions::bind(core.table());
    kw::relevance_range_resolve();
    kw::relevance_range_ready();
    check(!status().available && g_row.state == KILN_CAP_UNAVAILABLE && set_range(150.0f) == KILN_ERR_UNAVAILABLE,
          "an address is missing on this build: a range is answered with \"not available\"", g_row.text);
    for (uint32_t w = 0; w < 2; ++w) std::memcpy(after[w], reinterpret_cast<const void*>(at(w)), 16);
    check(std::memcmp(before, after, sizeof before) == 0 && links_on(0) == 0 && links_on(1) == 0,
          "...and not a byte of the two functions changed");
    g_no_avx2_address = false;
}

void test_link_refused() {
    g_use_refusing = true;
    kw::relevance_range_resolve();
    for (uint32_t w = 0; w < 2; ++w) {
        g_refuse = at(w);
        const std::string where = std::string("a link on ") + name_of(w) + " is refused: ";
        check(set_range(150.0f) == KILN_ERR_UNAVAILABLE && !status().available && !status().hooked &&
                  g_row.state == KILN_CAP_UNAVAILABLE && g_row.reason == KILN_CAP_REASON_FAULTED,
              (where + "a range is answered with \"not available\"").c_str(), g_row.text);
        check(links_on(0) == 0 && links_on(1) == 0 && listeners_on(world_gf::observerList::kStableId) == 0 && !kw::g_links[0] &&
                  !kw::g_links[1],
              (where + "nothing stays in").c_str());
        std::string d;
        check(calls_are_right(false, &d), (where + "the game's tests answer").c_str(), d);
        kw::relevance_range_pre();
        as_after_a_restart();
    }
    g_use_refusing = false;
    g_refuse = 0;
    kw::relevance_range_resolve();
}

void test_calls() {
    check(set_range(150.0f) == KILN_OK && status().hooked && links_on(0) == 1 && links_on(1) == 1 &&
              g_row.state == KILN_CAP_AVAILABLE,
          "a range is set: one link on each of the two functions", g_row.text);
    check(listeners_on(world_gf::relevanceScalar::kStableId) == 0 && listeners_on(world_gf::relevanceAvx2::kStableId) == 0 &&
              listeners_on(world_gf::observerList::kStableId) == 1,
          "...no listener on the two, one on ObserverList");
    std::string d;
    check(calls_are_right(false, &d), "a range, but no such creature lives: arguments, answers, registers and stack", d);
    two_creatures();
    const KilnWorldRelevanceStatus was = status();
    check(calls_are_right(true, &d), "two creatures with a range among others: arguments, answers, registers and stack", d);
    const KilnWorldRelevanceStatus s = status();
    check(s.scalar_hits > was.scalar_hits + 100 && s.avx2_hits > was.avx2_hits + 100 && s.faults == was.faults && !s.faulted,
          "...counted for both functions");

    // the edges of 150 m: 2 m on either side keep the last answer
    Track t;
    t.id = 1000;
    t.answer = 0xffff;
    bool ok = true;
    for (uint32_t w = 0; w < 2; ++w)
        for (const auto& [x, before, want] : std::initializer_list<std::tuple<int, int, int>>{
                 {120, 1, 0}, {147, 1, 0}, {150, 1, 1}, {150, 0, 0}, {153, 0, 1}, {200, 0, 1}}) {
            const Called c = call(w, t, static_cast<uint16_t>(0xfffe | before), Position{x, 0, 0}, g_obs);
            ok = ok && (c.m.cur & 1) == want;
        }
    check(ok, "a range of 150 m: seen at 120 and 147, as before at 150, not seen at 153 and 200");

    const uint64_t allocations = t_allocations;
    Masks m;
    for (uint32_t i = 0; i < 20000; ++i) {
        t.id = i % 1100;
        game(i & 1)(&t, &m, &g_pos, g_thresholds, &g_obs);
    }
    check(t_allocations == allocations && m.calls == 20000, "20,000 calls, with and without a range: no allocation");
}

bool faults(uint32_t which, const Track& t, Masks& m, const void* o) {
    __try {
        game(which)(&t, &m, &g_pos, g_thresholds, o);
        return false;
    } __except (GetExceptionCode() == EXCEPTION_ACCESS_VIOLATION ? EXCEPTION_EXECUTE_HANDLER : EXCEPTION_CONTINUE_SEARCH) {
        return true;
    }
}

void test_faults() {
    for (uint32_t w = 0; w < 2; ++w)
        for (const uint32_t id : {5u, 1000u}) {
            Track t;
            t.id = id;
            t.act = kThrow;
            Masks m;
            int caught = 0;
            try {
                game(w)(&t, &m, &g_pos, g_thresholds, &g_obs);
            } catch (int e) {
                caught = e;
            }
            t.act = kFault;
            const std::string who = std::string(name_of(w)) + (id == 1000 ? " for an entity with a range: " : " for any other entity: ");
            check(caught == 4711 && faults(w, t, m, &g_obs) && m.cur == 0xffff && !status().faulted && status().available,
                  (who + "an exception or fault of the game's own passes through, Kiln stays on").c_str());
        }

    auto* page = static_cast<uint8_t*>(VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_NOACCESS));
    for (uint32_t w = 0; w < 2; ++w) {
        // Kiln's part after the game's test: the player list can't be read
        const kw_rel::EntityRange one[] = {{1000, 150.0f}};
        kw::g_snap.publish(reinterpret_cast<uintptr_t>(page), one, 1);
        Track t;
        t.id = 1000;
        t.answer = 0xabcd;
        Masks m;
        m.cur = 0x1234;
        check(!faults(w, t, m, page) && m.calls == 1 && m.cur == 0xabcd && m.prev == 0x1234 && m.pred == (0xabcd ^ 0x5a5a),
              (std::string(name_of(w)) + ": a fault in Kiln's part after the test: the game's answer stands").c_str());
        check(status().faulted && !status().available && status().faults >= 1 && status().active_entities == 0,
              "...it is noted, and the ranges are off", std::string(status().detail.ptr, status().detail.len));
        kw::relevance_range_pre();
        check(links_on(0) == 0 && links_on(1) == 0 && !status().hooked && g_row.reason == KILN_CAP_REASON_FAULTED &&
                  set_range(200.0f) == KILN_ERR_UNAVAILABLE,
              "...at the next step the links are out, and a new range is answered with \"not available\"", g_row.text);
        std::string d;
        check(calls_are_right(false, &d), "...the game's tests answer", d);
        as_after_a_restart();
        check(set_range(150.0f) == KILN_OK, "...after a restart a range works again");

        // and before it: the masks can't be read
        publish({{1000, 150.0f}});
        t.act = kNoMasks;
        const void* args[5] = {&t, page, &g_pos, g_thresholds, &g_obs};
        Kept k{};
        rl_call(reinterpret_cast<void*>(game(w)), args, &k);
        check(status().faulted && std::memcmp(k.gpr, rl_keep, sizeof rl_keep) == 0,
              (std::string(name_of(w)) + ": a fault in Kiln's part before the test: noted, the call comes back in order").c_str(),
              std::string(status().detail.ptr, status().detail.len));
        kw::relevance_range_pre();
        as_after_a_restart();
        check(set_range(150.0f) == KILN_OK, "...and on again");
    }
    VirtualFree(page, 0, MEM_RELEASE);
    two_creatures();
}

// ---- another mod on the same functions ----------------------------------------------------------------------------------
struct Other {
    uint64_t calls = 0;
    const void* args[5]{};
    uint16_t answer = 0;  // what it sees behind its call_original (raw, structured) or in its after listener
} g_other;
Fn g_other_behind[2]{};
template <uint32_t W>
void other_raw(const void* t, void* m, const void* p, const void* h, const void* o) {
    ++g_other.calls;
    g_other.args[0] = t, g_other.args[1] = m, g_other.args[2] = p, g_other.args[3] = h, g_other.args[4] = o;
    g_other_behind[W](t, m, p, h, o);
    g_other.answer = static_cast<Masks*>(m)->cur;
}
uintptr_t KILN_CALL other_structured(KilnHookCall2* c, void*) {
    ++g_other.calls;
    for (int i = 0; i < 5; ++i) g_other.args[i] = reinterpret_cast<const void*>(c->args[i]);
    const uintptr_t r = H->call_original2(c);
    g_other.answer = reinterpret_cast<Masks*>(c->args[1])->cur;
    return r;
}
void KILN_CALL other_mid(KilnRegisters* r, void*) {
    ++g_other.calls;
    g_other.args[0] = reinterpret_cast<const void*>(r->rcx), g_other.args[1] = reinterpret_cast<const void*>(r->rdx);
    g_other.args[2] = reinterpret_cast<const void*>(r->r8), g_other.args[3] = reinterpret_cast<const void*>(r->r9);
    g_other.args[4] = *reinterpret_cast<const void* const*>(r->rsp + 0x28);
}
void other_before(const void* t, void* m, const void* p, const void* h, const void* o) {
    ++g_other.calls;
    g_other.args[0] = t, g_other.args[1] = m, g_other.args[2] = p, g_other.args[3] = h, g_other.args[4] = o;
}

enum Kind { kRaw, kStructured, kMid, kListener, kKinds };
// mods hook the two functions through kiln.hooks; gameFunctions listeners there are Kiln's own services' only
const char* const kKindNames[] = {"a raw hook of another mod", "a structured hook of another mod", "a mid hook of another mod",
                                  "the listeners of another Kiln service"};
struct Installed {
    KilnHandle h = 0;
    kiln::gate::functions::Subscription before, after;
    explicit operator bool() const { return h || (before && after); }
    void out() {
        if (h) H->revoke(h);
        h = 0;
        before = {};
        after = {};
    }
};
Installed other_in(Kind kind, uint32_t w, KilnOwner owner) {
    Installed i;
    const uintptr_t a = at(w);
    if (kind == kRaw)
        H->raw_detour(owner, a, nullptr, reinterpret_cast<void*>(w ? &other_raw<1> : &other_raw<0>),
                      reinterpret_cast<void**>(&g_other_behind[w]), &i.h);
    if (kind == kStructured) H->detour2(owner, a, nullptr, 5, &other_structured, nullptr, &i.h);
    if (kind == kMid) H->mid(owner, a, 0, &other_mid, nullptr, &i.h);
    if (kind == kListener) {
        auto before = [](auto& e) { other_before(e.track, e.masks, e.position, e.thresholds, e.observers); };
        auto after = [](auto& e) { g_other.answer = static_cast<Masks*>(e.masks)->cur; };
        if (w) {
            i.before = world_gf::relevanceAvx2::before(owner, before);
            i.after = world_gf::relevanceAvx2::after(owner, after);
        } else {
            i.before = world_gf::relevanceScalar::before(owner, before);
            i.after = world_gf::relevanceScalar::after(owner, after);
        }
    }
    return i;
}

// One call for a creature with a range at 120 m, which the game's test does not see: does the other mod get the call with
// its arguments and, where it can look behind it, the finished answer? Is Kiln's answer there (if it is on)?
std::string g_not;  // what did not hold
bool both_work(Kind kind, uint32_t w, bool other_on, bool kiln_on) {
    Track t;
    t.id = 1000;
    t.answer = 0xffff;
    g_other = {};
    const Position p{120, 0, 0};
    const Called c = call(w, t, 0xffff, p, g_obs);
    const uint16_t want = kiln_on ? 0xfffe : 0xffff;
    const bool same = !other_on || std::memcmp(g_other.args, c.m.seen, sizeof g_other.args) == 0;
    const bool ok = c.args && c.kept && c.stack && c.m.cur == want && g_other.calls == (other_on ? 1u : 0u) && same &&
                    (!other_on || kind == kMid || g_other.answer == want);
    if (ok) return true;
    char b[240];
    std::snprintf(b, sizeof b, " [other %d Kiln %d: args %d registers %d stack %d answer %04x, not %04x; the other one: %llu calls, args %d, sees %04x]",
                  other_on, kiln_on, c.args, c.kept, c.stack, c.m.cur, want, static_cast<unsigned long long>(g_other.calls), same, g_other.answer);
    g_not += b;
    return false;
}

void test_other_mods() {
    for (int k = 0; k < kKinds; ++k)
        for (uint32_t w = 0; w < 2; ++w) {
            const Kind kind = static_cast<Kind>(k);
            const std::string who = std::string(kKindNames[k]) + " on " + name_of(w);
            std::string d;

            // Kiln first
            const KilnOwner a = kiln::reg::owner_create(kind == kListener ? "kiln.other" : "mod:other-a");
            Installed o = other_in(kind, w, a);
            const bool in = static_cast<bool>(o);
            const bool both = both_work(kind, w, true, true);
            const bool many = calls_are_right(true, &d, 400);
            o.out();
            const bool alone = both_work(kind, w, false, true);
            check(in && both && many && alone, (who + ", put in after the link: both work; it goes: the link works on").c_str(), d + g_not);

            // the other one first; Kiln's go and come beside it
            o = other_in(kind, w, a);
            set_range(0.0f);
            const bool kiln_gone = !status().hooked && both_work(kind, w, true, false);
            const bool back = set_range(150.0f) == KILN_OK;
            two_creatures();
            const bool both2 = both_work(kind, w, true, true);
            const bool many2 = calls_are_right(true, &d, 400);
            check(kiln_gone && back && both2 && many2, (who + ", there before the link: both work, and it works on without the link").c_str(), d + g_not);

            // its owner is unloaded: everything it has goes
            H->revoke_owner(a);
            o.before = {};
            o.after = {};
            kiln::reg::owner_revoke(a);
            check(both_work(kind, w, false, true) && calls_are_right(true, &d, 400) && status().hooked,
                  (who + ": its owner is unloaded: this one works on").c_str(), d + g_not);
            g_not.clear();
        }
}

void test_in_and_out() {
    KilnHooksStats a{}, b{};
    a.size = b.size = sizeof a;
    H->stats(&a);
    void* const behind[2] = {kw::g_behind[0], kw::g_behind[1]};
    bool ok = true;
    for (int i = 0; i < 300 && ok; ++i) {
        ok = set_range(0.0f) == KILN_OK && !status().hooked && !kw::g_links[0] && !kw::g_links[1] && set_range(150.0f) == KILN_OK &&
             status().hooked && kw::g_behind[0] == behind[0] && kw::g_behind[1] == behind[1];
    }
    H->stats(&b);
    check(ok && a.links_used == b.links_used && a.targets == b.targets,
          "the last range goes and one comes back, 300 times: the same two links, the same way on behind them",
          std::to_string(a.links_used) + " link slots before, " + std::to_string(b.links_used) + " after");
    two_creatures();

    // the mod that set the range is unloaded
    const KilnOwner m = kiln::reg::owner_create("mod:short");
    set_range(0.0f);
    check(kw::kRelevanceTable.set_template(m, kGuid, 150.0f) == KILN_OK && status().hooked, "a second mod sets the range");
    kiln::reg::owner_revoke(m);
    kw::relevance_range_pre();
    std::string d;
    check(!status().hooked && status().active_entities == 0 && calls_are_right(false, &d),
          "...it is unloaded: the links are out at the next step, the game's tests answer", d);
    check(set_range(150.0f) == KILN_OK, "...and in again for the next mod");
    two_creatures();
}

// ---- workers calling meanwhile --------------------------------------------------------------------------------------------
void test_while_workers_call(int beside, ULONGLONG ms) {  // beside: a Kind that goes in and out too, -1 = none
    publish({{1000, 150.0f}});  // from here on no other of the workers' entities is within a range of its own
    std::mutex wrong_mutex;
    std::string first_wrong;
    std::atomic<bool> stop{false};
    std::atomic<uint64_t> calls{0}, seen_with{0}, wrong{0};
    std::vector<std::thread> workers;
    for (uint32_t n = 0; n < 4; ++n)
        workers.emplace_back([&, n] {
            std::mt19937 rng(n);
            uint64_t c = 0, with = 0;
            while (!stop.load(std::memory_order_relaxed)) {
                Track t;
                t.id = rng() % 2 ? 1000 : 1 + rng() % 5000;
                t.answer = 0xffff;
                const Position p{120, 0, 0};
                const uint32_t w = rng() & 1;
                Masks m;
                game(w)(&t, &m, &p, g_thresholds, &g_obs);
                const void* args[5] = {&t, &m, &p, g_thresholds, &g_obs};
                const bool ours = t.id == 1000 && m.cur == 0xfffe;
                if (m.calls != 1 || m.which != w || std::memcmp(m.seen, args, sizeof args) != 0 || !(ours || m.cur == 0xffff))
                    if (wrong.fetch_add(1) < 4) {
                        char b[200];
                        std::snprintf(b, sizeof b, "; wrong: %s, entity %u, %u calls of the game's test (%u), arguments %s, answer %04x",
                                      name_of(w), t.id, m.calls, m.which, std::memcmp(m.seen, args, sizeof args) ? "not the same" : "the same", m.cur);
                        std::lock_guard lock(wrong_mutex);
                        first_wrong += b;
                    }
                with += ours;
                ++c;
            }
            calls.fetch_add(c);
            seen_with.fetch_add(with);
        });
    const KilnOwner other = beside < 0 ? 0 : kiln::reg::owner_create(beside == kListener ? "kiln.busy" : "mod:busy");
    std::vector<kw_rel::EntityRange> many;
    for (uint32_t i = 0; i < 3000; ++i) many.push_back({10000 + i, 150.0f});
    many.push_back({1000, 150.0f});
    const ULONGLONG end = GetTickCount64() + ms;
    uint64_t rounds = 0;
    bool ok = true;
    while (GetTickCount64() < end && ok) {
        switch (rounds++ % (beside < 0 ? 5 : 6)) {
            case 0: publish({{1000, 150.0f}}); break;
            case 1: kw::g_snap.publish(reinterpret_cast<uintptr_t>(&g_obs), many.data(), many.size()); break;
            case 2: kw::g_snap.clear(); break;
            case 3: ok = set_range(0.0f) == KILN_OK; break;
            case 4: ok = set_range(150.0f) == KILN_OK; publish({{1000, 150.0f}, {7, 0.5f}}); break;
            case 5: {
                Installed o = other_in(static_cast<Kind>(beside), static_cast<uint32_t>(rounds / 6 & 1), other);
                ok = static_cast<bool>(o);
                o.out();
                break;
            }
        }
    }
    stop.store(true);
    for (std::thread& t : workers) t.join();
    check(ok && !wrong.load() && calls.load() > 10000 && seen_with.load() > 0 && !status().faulted,
          beside < 0 ? "four workers call while ranges come and go and the links go in and out: every answer is the game's or Kiln's"
                     : ("...and beside the links, in and out: " + std::string(kKindNames[beside])).c_str(),
          std::to_string(calls.load()) + " calls, " + std::to_string(seen_with.load()) + " with the range, " +
              std::to_string(rounds) + " changes, " + std::to_string(wrong.load()) + " wrong" + first_wrong);
    if (!status().hooked) set_range(150.0f);
    two_creatures();
}

// ---- cost -------------------------------------------------------------------------------------------------------------------
// The listeners the links replace, as they were in the 0.2.0-dev.33.37 version of relevance_range.cpp, for an entity
// without a range (none of the measured ones has one).
thread_local bool t_old_pending = false;
struct OldRead {
    const void* track;
    const void* observers;
    float range;
    bool matched;
};
void old_read_body(void* arg) {
    auto& x = *static_cast<OldRead*>(arg);
    const uint32_t id = kw_rel::read_raw<uint32_t>(static_cast<const uint8_t*>(x.track), 0);
    x.matched = kw::g_snap.lookup(reinterpret_cast<uintptr_t>(x.observers), id, &x.range);
}
void old_before(world_gf::relevanceScalar::BeforeEvent& ev) {
    t_old_pending = false;
    if (!ev.track || !ev.masks || !ev.observers || kw::g_snap.empty()) return;
    OldRead x{ev.track, ev.observers, 0.0f, false};
    kw::SehFault fault{};
    if (kw::seh_call_detail(&old_read_body, &x, &fault)) t_old_pending = x.matched;
}
void old_after(world_gf::relevanceScalar::AfterEvent& ev) {
    const bool pending = t_old_pending;
    t_old_pending = false;
    if (ev.unwinding() || ev.cancelled() || !pending) return;
    std::abort();
}

constexpr uint32_t kEntities = 4096;
struct Timed {
    double one = 0, four = 0;  // ns a call: one thread alone, and each of four at once
};
Timed time_calls() {
    static std::vector<Track> tracks;
    if (tracks.empty()) {
        tracks.resize(kEntities);
        for (uint32_t i = 0; i < kEntities; ++i) tracks[i].id = 20000 + i * 7;
    }
    auto pass = [](Masks* masks) {
        LARGE_INTEGER f, a, b;
        QueryPerformanceFrequency(&f);
        const Fn fn = game(0);
        QueryPerformanceCounter(&a);
        for (int r = 0; r < 4; ++r)
            for (uint32_t i = 0; i < kEntities; ++i) fn(&tracks[i], &masks[i & 63], &g_pos, g_thresholds, &g_obs);
        QueryPerformanceCounter(&b);
        return 1e9 * static_cast<double>(b.QuadPart - a.QuadPart) / static_cast<double>(f.QuadPart) / (4.0 * kEntities);
    };
    Timed out{1e9, 1e9};
    std::vector<Masks> mine(64);
    for (int r = 0; r < 25; ++r) out.one = std::min(out.one, pass(mine.data()));
    std::atomic<int> ready{0};
    double each[4] = {1e9, 1e9, 1e9, 1e9};
    std::vector<std::thread> ts;
    for (int n = 0; n < 4; ++n)
        ts.emplace_back([&, n] {
            std::vector<Masks> m(64);
            ready.fetch_add(1);
            while (ready.load() < 4) YieldProcessor();
            for (int r = 0; r < 25; ++r) each[n] = std::min(each[n], pass(m.data()));
        });
    for (std::thread& t : ts) t.join();
    out.four = (each[0] + each[1] + each[2] + each[3]) / 4;
    return out;
}
Timed g_bare;
void show(const char* what, const Timed& t) {
    std::printf("  %-64s %7.1f ns alone  %7.1f ns with four threads\n", what, t.one, t.four);
    std::fflush(stdout);
}

void test_cost_of_a_call() {
    std::vector<kw_rel::EntityRange> ten;
    for (uint32_t i = 0; i < 10; ++i) ten.push_back({1000 + i, 300.0f});
    const auto ranges = [&] { kw::g_snap.publish(reinterpret_cast<uintptr_t>(&g_obs), ten.data(), ten.size()); };
    std::printf("\none call for an entity without a range, the stand-in's own time in it:\n");
    show("before the first range (nothing of Kiln there)", g_bare);
    ranges();
    const Timed link = time_calls();
    show("the link, ten creatures with a range", link);
    set_range(0.0f);
    const Timed gone = time_calls();
    show("the last range gone, the link out", gone);

    const KilnOwner o = kiln::reg::owner_create("kiln.world.before");
    Timed listeners, listeners_gone;
    {
        auto b = world_gf::relevanceScalar::before(o, &old_before);
        auto a = world_gf::relevanceScalar::after(o, &old_after);
        check(a && b, "the listeners of before go in for the comparison");
        ranges();
        listeners = time_calls();
        show("the two listeners the link replaces, ten creatures with a range", listeners);
        kw::g_snap.clear();
    }
    listeners_gone = time_calls();
    show("those listeners gone again", listeners_gone);
    const double added = link.one - g_bare.one, was = listeners.one - g_bare.one;
    char line[200];
    std::snprintf(line, sizeof line, "%.1f ns a call instead of %.1f; 19,063 entities: %.2f ms a step instead of %.2f, over all workers",
                  added, was, added * 19063 / 1e6, was * 19063 / 1e6);
    check(added < was, "the link costs less than the listeners it replaces", line);
    set_range(150.0f);
    two_creatures();
}

void test_shutdown() {
    kw::relevance_range_shutdown();
    std::string d;
    check(!status().hooked && calls_are_right(false, &d), "kiln.world stops: the links are out, the game's tests answer", d);
}

}  // namespace

int main() {
    g_world_thread = GetCurrentThreadId();
    wchar_t tmp[MAX_PATH];
    GetTempPathW(MAX_PATH, tmp);
    g_state_dir = std::filesystem::path(tmp) / L"kiln-relevance-link-test";
    setup_image();
    auto* hooks = service("kiln.hooks");
    auto* gate = service("kiln.gate");
    check(hooks && gate, "kiln.hooks and kiln.gate are registered services");
    if (!hooks || !gate) return 1;
    H = static_cast<const KilnHooksApi*>(hooks->table);
    check(hooks->init() && gate->init(), "kiln.hooks and kiln.gate start");
    kiln::hooks::boot_complete();

    g_refusing = *H;
    g_refusing.raw_detour = [](KilnOwner o, uintptr_t t, const KilnHookOrder* order, void* fn, void** original, KilnHandle* out) {
        return t == g_refuse ? KILN_ERR_UNAVAILABLE : H->raw_detour(o, t, order, fn, original, out);
    };
    g_caps.header = {sizeof g_caps, KILN_CAPS_VERSION};
    g_caps.report = [](KilnOwner, KilnStr name, uint32_t state, uint32_t reason, KilnStr text) -> KilnResult {
        if (sv_is(name, "world.relevance_range")) g_row = Row{state, reason, std::string(text.ptr, text.len)};
        return KILN_OK;
    };
    g_kiln.size = sizeof g_kiln;
    g_kiln.service = &host_service;
    g_kiln.constant = &host_constant;
    g_kiln.feature = [](KilnStr) { return true; };
    g_kiln.on_tick_thread = [] { return GetCurrentThreadId() == g_world_thread; };
    kw::g_api = &g_kiln;
    kw::g_owner = kiln::reg::owner_create("kiln.world");
    kw::L.world_storage = 0x10;
    kw::L.storage_entities = 0x200;
    kw::L.entity_id = 0;
    kw::L.map.bits = 0x00, kw::L.map.cap = 0x08, kw::L.map.keys = 0x10, kw::L.map.values = 0x18, kw::L.map.count = 0x20;
    g_mod = kiln::reg::owner_create("mod:creatures");

    test_address_missing();
    static kiln::gate::GameFunctionsCore core(function_env());
    kiln::gate::functions::bind(core.table());
    kw::relevance_range_resolve();
    kw::relevance_range_ready();
    check(status().available == 1 && g_row.state == KILN_CAP_AVAILABLE, "all addresses there: available", g_row.text);
    set_player(g_obs, 1.0f);
    set_player(g_other_obs, 1.0f);
    test_without_a_range();
    g_bare = time_calls();
    test_link_refused();
    test_calls();
    test_faults();
    test_other_mods();
    test_in_and_out();
    const char* longer = std::getenv("KILN_LINK_TEST_MS");  // to look for something rare
    for (int beside = -1; beside < kKinds; ++beside) test_while_workers_call(beside, longer ? std::strtoull(longer, nullptr, 10) : 1500);
    test_cost_of_a_call();
    test_shutdown();
    if (g_fail)
        for (const std::string& l : g_lines) std::printf("  log: %s\n", l.c_str());
    std::printf("relevance_link_test: %d passed, %d failed\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
