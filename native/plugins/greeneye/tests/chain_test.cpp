// SPDX-License-Identifier: MIT
// Greeneye mods' hooks in kiln.hooks' chain: hot.cpp (the production hook owner) against the real registry engine
// (core/src/services/hooks_chain*.cpp), stand-in game functions with unwind data, under Wine, no game.
//
//   native/plugins/greeneye/tests/chain.sh        builds greeneye-chain-test and runs it
//
// What it pins (docs/kiln/engines/greeneye.md "Kiln's hook chain"): a Greeneye hook at a function's start is a raw link of
// the mod's own owner, priority 1, newest first, so a Kiln link on the same function reads the game's call from caller();
// the order against Kiln's links and other mods; hot reloads and declined starts; every case that keeps Greeneye's own
// jump; redirectCall (the case it does not fix); threads calling the function while the hook is written and swapped.
// The assertions do not depend on the chain existing: without KILN_GREENEYE_HAS_CHAIN (greeneye_internal.h) the same
// scenarios run Greeneye's own jump, and the ones that pin the chain fail ("red").
#include "../src/hot.cpp"

#include <array>
#include <atomic>
#include <thread>

#include "nlohmann/json.hpp"

#include "chain_host.h"
#include "kiln_hook.hpp"
#include "services/hooks_chain.h"

namespace chain = kiln::hooks::chain;

// ---------------------------------------------------------------------------------------------------------------------
// What the registry engine takes from kiln-core
namespace {
std::mutex g_log_mutex;
std::vector<std::string> g_log;
}  // namespace
namespace kiln::log {
void writef(int level, const char*, const char* fmt, ...) {
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    std::lock_guard lock(g_log_mutex);
    g_log.push_back(std::string(level == KILN_LOG_ERROR ? "E " : level == KILN_LOG_WARN ? "W " : "I ") + buf);
}
}  // namespace kiln::log
namespace kiln {
std::string to_utf8(std::wstring_view w) {
    if (w.empty()) return {};
    std::string s(static_cast<size_t>(WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), nullptr, 0,
                                                          nullptr, nullptr)), 0);
    WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), s.data(), static_cast<int>(s.size()), nullptr,
                        nullptr);
    return s;
}
std::string utc_now() { return "2026-01-01T00:00:00Z"; }
}  // namespace kiln

// ---------------------------------------------------------------------------------------------------------------------
// The game: functions with unwind data (the real game's have it, and a Greeneye hook is chained only at one that does),
// each with a call site that calls it directly (E8 rel32).
namespace {
std::atomic<int> g_real[48];  // how often game function K really ran
}
extern "C" {
__declspec(noinline) uint64_t touch(uint64_t v) { return v ^ 0x5A5Aull; }
#define GAME(K)                                                                                                       \
    __declspec(noinline) uint64_t game##K(uint64_t a, uint64_t b) { ++g_real[K]; return touch(a * 7 + b + K) + K; }  \
    __declspec(noinline) uint64_t site##K(uint64_t a, uint64_t b) { return game##K(a, b) + 1; }
GAME(1) GAME(2) GAME(3) GAME(4) GAME(5) GAME(6) GAME(7) GAME(8) GAME(9) GAME(10) GAME(11) GAME(12) GAME(13) GAME(14)
GAME(15) GAME(16) GAME(17) GAME(18) GAME(19) GAME(20) GAME(21) GAME(22) GAME(23) GAME(24) GAME(25) GAME(26) GAME(27)
GAME(28) GAME(29) GAME(30) GAME(31) GAME(32) GAME(33) GAME(34)
}
// A function Greeneye's loader finds by the pattern of the game's UiCommandLoop (hot::InstallSafePoint), and one with a long
// body of nops that is never run (a place inside a function to hook).
asm(R"(
    .intel_syntax noprefix
    .text
    .globl game_ui_loop
    .def game_ui_loop
    .scl 2
    .type 32
    .endef
    .p2align 4
game_ui_loop:
    .seh_proc game_ui_loop
    .byte 0x40
    push rbx
    .seh_pushreg rbx
    push rbp
    .seh_pushreg rbp
    push rsi
    .seh_pushreg rsi
    push rdi
    .seh_pushreg rdi
    push r12
    .seh_pushreg r12
    push r13
    .seh_pushreg r13
    push r14
    .seh_pushreg r14
    push r15
    .seh_pushreg r15
    sub rsp, 0x98
    .seh_stackalloc 0x98
    .seh_endprologue
    lea rax, [rcx + 0x34F10]
    mov rcx, 1
    call touch
    add rsp, 0x98
    pop r15
    pop r14
    pop r13
    pop r12
    pop rdi
    pop rsi
    pop rbp
    pop rbx
    ret
    .seh_endproc
    .p2align 4
    .globl game_never
    .def game_never
    .scl 2
    .type 32
    .endef
game_never:
    .seh_proc game_never
    sub rsp, 40
    .seh_stackalloc 40
    .seh_endprologue
    .rept 48
    nop
    .endr
    add rsp, 40
    ret
    .seh_endproc
    .att_syntax
)");
// A call site of game29 whose layout is fixed, for the refusals: a 3-byte instruction, the call, then a 4-byte one. A Kiln
// link at game_cover_mov takes the call with it (its jump covers more than the mov); game_cover_after is no call.
asm(R"(
    .intel_syntax noprefix
    .text
    .p2align 4
    .globl game_cover_site
    .def game_cover_site
    .scl 2
    .type 32
    .endef
game_cover_site:
    .seh_proc game_cover_site
    sub rsp, 40
    .seh_stackalloc 40
    .seh_endprologue
    .globl game_cover_mov
game_cover_mov:
    mov rax, rcx
    .globl game_cover_call
game_cover_call:
    call game29
    .globl game_cover_after
game_cover_after:
    add rax, 1
    add rsp, 40
    ret
    .seh_endproc
    .att_syntax
)");
// A call whose every register, flag and stack argument is known (held-registers): game_regs_site loads them all, calls, and
// writes down what it gets back; game_regs_callee writes down what it was called with. Runs without a hook, with Kiln's
// mid link on the call, and with the mod's redirect behind it must write down the same.
extern "C" {
struct RegsSeen {
    uint64_t gpr[16];  // rax rbx rcx rdx rsi rdi rbp rsp r8..r15
    uint64_t flags, arg5, arg6, ret;
    alignas(16) uint8_t xmm[16][16];
};
alignas(16) RegsSeen g_regs_in, g_regs_after;
alignas(16) uint8_t g_regs_xmm[16][16];  // what the site loads
void* g_regs_next = nullptr;             // what the mod's detour calls on
uint8_t g_regs_detours = 0;
}
#define REGS_SAVE(BLOCK)                                                                                               \
    "mov [rip + " BLOCK "], rax\n mov [rip + " BLOCK " + 8], rbx\n mov [rip + " BLOCK " + 16], rcx\n"                     \
    "mov [rip + " BLOCK " + 24], rdx\n mov [rip + " BLOCK " + 32], rsi\n mov [rip + " BLOCK " + 40], rdi\n"               \
    "mov [rip + " BLOCK " + 48], rbp\n mov [rip + " BLOCK " + 56], rsp\n mov [rip + " BLOCK " + 64], r8\n"                \
    "mov [rip + " BLOCK " + 72], r9\n mov [rip + " BLOCK " + 80], r10\n mov [rip + " BLOCK " + 88], r11\n"                \
    "mov [rip + " BLOCK " + 96], r12\n mov [rip + " BLOCK " + 104], r13\n mov [rip + " BLOCK " + 112], r14\n"             \
    "mov [rip + " BLOCK " + 120], r15\n pushfq\n pop qword ptr [rip + " BLOCK " + 128]\n"                               \
    ".irp n,0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15\n movdqu xmmword ptr [rip + " BLOCK " + 160 + 16*\\n], xmm\\n\n .endr\n"
asm(".intel_syntax noprefix\n .text\n .p2align 4\n"
    ".globl game_regs_callee\n .def game_regs_callee; .scl 2; .type 32; .endef\n"
    "game_regs_callee:\n" REGS_SAVE("g_regs_in")
    "mov rax, [rsp + 0x28]\n mov [rip + g_regs_in + 136], rax\n mov rax, [rsp + 0x30]\n mov [rip + g_regs_in + 144], rax\n"
    "mov rax, [rsp]\n mov [rip + g_regs_in + 152], rax\n"
    "mov rax, 0x7777\n movq xmm0, rax\n mov rax, 0x1234567890\n cmp rax, rax\n stc\n ret\n"
    ".p2align 4\n .globl game_regs_detour\n .def game_regs_detour; .scl 2; .type 32; .endef\n"
    "game_regs_detour:\n mov byte ptr [rip + g_regs_detours], 1\n jmp qword ptr [rip + g_regs_next]\n"
    ".p2align 4\n .globl game_regs_site\n .def game_regs_site; .scl 2; .type 32; .endef\n"
    "game_regs_site:\n .seh_proc game_regs_site\n"
    "push rbx\n .seh_pushreg rbx\n push rbp\n .seh_pushreg rbp\n push rsi\n .seh_pushreg rsi\n push rdi\n .seh_pushreg rdi\n"
    "push r12\n .seh_pushreg r12\n push r13\n .seh_pushreg r13\n push r14\n .seh_pushreg r14\n push r15\n .seh_pushreg r15\n"
    "sub rsp, 0xE8\n .seh_stackalloc 0xE8\n .seh_endprologue\n"
    ".irp n,6,7,8,9,10,11,12,13,14,15\n movdqu xmmword ptr [rsp + 0x40 + 16*(\\n-6)], xmm\\n\n .endr\n"
    ".irp n,0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15\n movdqu xmm\\n, xmmword ptr [rip + g_regs_xmm + 16*\\n]\n .endr\n"
    "mov rax, 0x5555\n mov [rsp + 0x20], rax\n mov rax, 0x6666\n mov [rsp + 0x28], rax\n"
    "mov rax, 0x1001\n mov rbx, 0x1002\n mov rcx, 0x1003\n mov rdx, 0x1004\n mov rsi, 0x1005\n mov rdi, 0x1006\n"
    "mov rbp, 0x1007\n mov r8, 0x1008\n mov r9, 0x1009\n mov r10, 0x100A\n mov r11, 0x100B\n mov r12, 0x100C\n"
    "mov r13, 0x100D\n mov r14, 0x100E\n mov r15, 0x100F\n cmp r8, r9\n"
    ".globl game_regs_call\n game_regs_call:\n call game_regs_callee\n"
    REGS_SAVE("g_regs_after")
    ".irp n,6,7,8,9,10,11,12,13,14,15\n movdqu xmm\\n, xmmword ptr [rsp + 0x40 + 16*(\\n-6)]\n .endr\n"
    "add rsp, 0xE8\n pop r15\n pop r14\n pop r13\n pop r12\n pop rdi\n pop rsi\n pop rbp\n pop rbx\n ret\n .seh_endproc\n"
    ".att_syntax\n");
extern "C" {
void game_ui_loop(void* app);
void game_never();
uint64_t game_cover_site(uint64_t a, uint64_t b);
void game_cover_mov();
void game_cover_call();
void game_cover_after();
void game_regs_site();
void game_regs_call();
void game_regs_callee();
void game_regs_detour();
}

namespace {
using Fn = uint64_t (*)(uint64_t, uint64_t);
uint8_t* const g_game[] = {nullptr, (uint8_t*)&game1, (uint8_t*)&game2, (uint8_t*)&game3, (uint8_t*)&game4, (uint8_t*)&game5,
                           (uint8_t*)&game6, (uint8_t*)&game7, (uint8_t*)&game8, (uint8_t*)&game9, (uint8_t*)&game10,
                           (uint8_t*)&game11, (uint8_t*)&game12, (uint8_t*)&game13, (uint8_t*)&game14, (uint8_t*)&game15,
                           (uint8_t*)&game16, (uint8_t*)&game17, (uint8_t*)&game18, (uint8_t*)&game19, (uint8_t*)&game20,
                           (uint8_t*)&game21, (uint8_t*)&game22, (uint8_t*)&game23, (uint8_t*)&game24, (uint8_t*)&game25,
                           (uint8_t*)&game26, (uint8_t*)&game27, (uint8_t*)&game28, (uint8_t*)&game29, (uint8_t*)&game30,
                           (uint8_t*)&game31, (uint8_t*)&game32, (uint8_t*)&game33, (uint8_t*)&game34};
const Fn g_site[] = {nullptr, &site1, &site2, &site3, &site4, &site5, &site6, &site7, &site8, &site9, &site10, &site11, &site12,
                     &site13, &site14, &site15, &site16, &site17, &site18, &site19, &site20, &site21, &site22, &site23, &site24,
                     &site25, &site26, &site27, &site28, &site29, &site30, &site31, &site32, &site33,
                     &site34};
uintptr_t at(int k) { return reinterpret_cast<uintptr_t>(g_game[k]); }
// What game function K gives for (a, b), and what its call site gives.
uint64_t want(int k, uint64_t a, uint64_t b) { return ((a * 7 + b + k) ^ 0x5A5Aull) + k; }

// The return address of site K's call of game K (the address after its E8): what caller() must report.
uintptr_t site_ret(int k) {
    const auto* p = reinterpret_cast<const uint8_t*>(g_site[k]);
    for (size_t i = 0; i + 5 < 64; ++i) {
        int32_t rel;
        std::memcpy(&rel, p + i + 1, 4);
        if (p[i] == 0xE8 && reinterpret_cast<uintptr_t>(p + i + 5) + static_cast<intptr_t>(rel) == at(k))
            return reinterpret_cast<uintptr_t>(p + i + 5);
    }
    return 0;
}
// The call itself, as found before any hook (main asks for each first: a Kiln link on a call leaves no E8 to find).
uint8_t* site_call(int k) {
    static uint8_t* found[48];
    if (!found[k]) found[k] = reinterpret_cast<uint8_t*>(site_ret(k) - 5);
    return found[k];
}

int g_fail = 0, g_pass = 0;
void check(bool ok, const char* what, const std::string& detail = "") {
    std::printf("%s %s%s%s\n", ok ? "PASS" : "FAIL", what, detail.empty() ? "" : ": ", detail.c_str());
    std::fflush(stdout);
    ok ? ++g_pass : ++g_fail;
}

// ---------------------------------------------------------------------------------------------------------------------
// A Greeneye mod's detour, as the mods write them: a lease, then the original (adds `add` to the result).
std::mutex g_trace_mutex;
std::string g_trace;  // the tags of the detours that ran, in order
template <int K>
struct D {
    static inline void* token = nullptr;
    static inline Fn orig = nullptr;
    static inline std::atomic<int> calls{0};
    static inline char tag = '?';
    static uint64_t fn(uint64_t a, uint64_t b) {
        const bool active = hot::Enter(token);
        struct Leave { ~Leave() { hot::Leave(); } } leave;
        if (!active) return orig(a, b);
        ++calls;
        {
            std::lock_guard lock(g_trace_mutex);
            g_trace += tag;
        }
        return orig(a, b) + 1000;
    }
    // GreeneyeModStart's hook() of game function `g`; the original it gets is what the detour calls on.
    static bool hook(const GreeneyeHost* host, uint8_t* target, const uint8_t* prologue = nullptr, size_t prologue_len = 0) {
        token = host->token;
        orig = reinterpret_cast<Fn>(host->hook(target, reinterpret_cast<void*>(&fn), 12, prologue, prologue_len));
        return orig != nullptr;
    }
};

// A Kiln link on game function K at priority `priority`: reads caller() and passes on.
template <int K>
struct P {
    static inline Fn orig = nullptr;
    static inline KilnHandle handle = 0;
    static inline std::atomic<uintptr_t> caller{0};
    static inline std::atomic<int> calls{0};
    static uint64_t fn(uint64_t a, uint64_t b) {
        caller = chain::caller_of(handle);
        ++calls;
        return orig(a, b);
    }
    static bool install(uintptr_t target, int32_t priority = 0) {
        KilnHookOrder o{};
        o.size = sizeof o;
        o.priority = priority;
        o.label = KilnStr{"kiln/probe", 10};
        return gh::g_hooks->raw_detour(1, target, &o, reinterpret_cast<void*>(&fn), reinterpret_cast<void**>(&orig), &handle) ==
               KILN_OK;
    }
};

// ---------------------------------------------------------------------------------------------------------------------
// The registry's own table for Greeneye (the three entries PlaceLink uses, and revoke)
uintptr_t g_image_lo = 0, g_image_hi = 0;
std::vector<uint8_t> g_text_file;  // .text as the exe file has it: the live bytes before any hook, for read_original
uint8_t* g_text = nullptr;
std::atomic<uint32_t> g_pad_targets{0};  // registry targets other users hold (the full and reserve cases)
chain::Order order_of(const KilnHookOrder* o) {
    chain::Order r;
    if (o && o->size >= sizeof(KilnHookOrder)) {
        r.priority = o->priority;
        r.label = std::string(o->label.ptr ? o->label.ptr : "", o->label.ptr ? o->label.len : 0);
        r.newest_first = o->size >= offsetof(KilnHookOrder, flags) + sizeof(o->flags) && (o->flags & KILN_HOOK_NEWEST_FIRST);
    }
    return r;
}
KilnResult KILN_CALL t_raw_detour(KilnOwner owner, uintptr_t target, const KilnHookOrder* order, void* fn, void** original,
                                  KilnHandle* out) {
    if (!fn || target < g_image_lo || target >= g_image_hi) return KILN_ERR_INVALID_ARGUMENT;
    return chain::install_raw(owner, target, order_of(order), fn, original, out);
}
KilnResult KILN_CALL t_revoke(KilnHandle h) { return chain::revoke(h); }
KilnResult KILN_CALL t_stats(KilnHooksStats* out) {
    if (!out || out->size < offsetof(KilnHooksStats, targets_cap) + sizeof(out->targets_cap)) return KILN_ERR_INVALID_ARGUMENT;
    const chain::Stats s = chain::stats();
    out->targets = s.targets + g_pad_targets.load();
    out->targets_cap = s.targets_cap;
    return KILN_OK;
}
KilnResult KILN_CALL t_code_state(uintptr_t address, size_t, uint32_t* state, uint64_t* generation) {
    *state = chain::chain_of(address).empty() ? KILN_CODE_ORIGINAL : KILN_CODE_MANAGED;  // a Kiln detour is on a hooked target
    *generation = 0;
    return KILN_OK;
}
#ifdef KILN_GREENEYE_HAS_HELD_CALL
KilnResult KILN_CALL t_redirect_call(KilnOwner owner, uintptr_t site, uintptr_t from, uintptr_t to, uintptr_t* now) {
    return chain::redirect_call(owner, site, from, to, now);
}
#endif
KilnHooksApi make_hooks() {
    KilnHooksApi t{};
    t.header = {sizeof(KilnHooksApi), KILN_HOOKS_VERSION};
    t.raw_detour = &t_raw_detour;
    t.revoke = &t_revoke;
    t.stats = &t_stats;
    t.code_state = &t_code_state;
#ifdef KILN_GREENEYE_HAS_HELD_CALL
    t.redirect_call = &t_redirect_call;
#endif
    return t;
}
const KilnHooksApi g_hooks_table = make_hooks();

constexpr KilnOwner kDeadOwner = 77;
std::string owner_name(KilnOwner o) {
    for (const auto& [id, owner] : gh::g_owners)
        if (owner == o) return "greeneye:" + id;
    return o == 1 ? "kiln-test" : o == 3 ? "greeneye:?" : "owner " + std::to_string(o);
}
bool owner_alive(KilnOwner o) { return o != kDeadOwner; }
bool file_bytes(uintptr_t a, uint8_t* out, size_t n) {  // the registry's and Greeneye's view of the exe file's code
    const auto lo = reinterpret_cast<uintptr_t>(g_text);
    if (a < lo || a + n > lo + g_text_file.size()) return false;
    std::memcpy(out, g_text_file.data() + (a - lo), n);
    return true;
}
bool code_reader(uintptr_t a, void* out, size_t n) { return file_bytes(a, static_cast<uint8_t*>(out), n); }

// The chain on game function K, the labels in order ("greeneye:a,kiln/probe").
std::string order_labels(uintptr_t target) {
    std::string s;
    for (KilnHandle h : chain::chain_of(target)) {
        chain::LinkInfo li;
        if (chain::link_info(h, &li)) s += (s.empty() ? "" : ",") + li.label;
    }
    return s;
}
std::string order_labels(int k) { return order_labels(at(k)); }
chain::Stats stats_now() { return chain::stats(); }
bool bytes_are_jump(uintptr_t target) {  // Greeneye's own jump: mov rax, imm64; jmp rax
    const auto* p = reinterpret_cast<const uint8_t*>(target);
    return p[0] == 0x48 && p[1] == 0xB8 && p[10] == 0xFF && p[11] == 0xE0;
}

// ---------------------------------------------------------------------------------------------------------------------
// 1. A Kiln link is on the function first, then the mod hooks it
void scenario_kiln_first() {
    std::puts("== 1 kiln-first");
    P<1>::install(at(1));
    gh::g_owners["a"] = 11;
    gh::Mod mod("a");
    D<1>::tag = 'a';
    check(mod.start([](const GreeneyeHost* h) { return D<1>::hook(h, g_game[1]); }), "the mod starts");
    const int real = g_real[1];
    check(site1(2, 3) == want(1, 2, 3) + 1000 + 1, "the call gives the game's value plus the detour's");
    check(g_real[1] == real + 1 && D<1>::calls == 1, "the game ran once, the detour once");
    check(P<1>::caller == site_ret(1), "the Kiln link reads the game's call site from caller()",
          "caller " + std::to_string(P<1>::caller.load()) + ", the site " + std::to_string(site_ret(1)));
    check(order_labels(1) == "greeneye:a,kiln/probe", "chain on the function: the mod's link, then Kiln's", order_labels(1));
    chain::check_foreign();
    check(stats_now().foreign_over == 0, "nobody hooked over Kiln's detour", std::to_string(stats_now().foreign_over));
    check(kgreeneye::logged("a: 1 hook(s) in Kiln's hook chain"), "the start says how many hooks are in the chain");
#ifdef KILN_GREENEYE_HAS_CHAIN
    size_t chained = 0;
    for (const auto& st : hot::Describe())
        if (st.id == "a") chained = st.chained;
    check(chained == 1, "the mod's status counts its chained hook", std::to_string(chained));
#endif
}

// 2. The mod hooks first, then a Kiln link joins
void scenario_greeneye_first() {
    std::puts("== 2 greeneye-first");
    gh::g_owners["b"] = 12;
    gh::Mod mod("b");
    D<2>::tag = 'b';
    check(mod.start([](const GreeneyeHost* h) { return D<2>::hook(h, g_game[2]); }), "the mod starts");
    const uint32_t before = stats_now().foreign_before;
    check(P<2>::install(at(2)), "a Kiln link joins the function afterwards");
    check(order_labels(2) == "greeneye:b,kiln/probe", "chain on the function: the mod's link, then Kiln's", order_labels(2));
    check(stats_now().foreign_before == before, "Kiln found no other module's hook on the function",
          std::to_string(stats_now().foreign_before - before));
    site2(2, 3);
    check(P<2>::caller == site_ret(2), "the Kiln link reads the game's call site from caller()");
    check(D<2>::calls == 1 && g_real[2] == 1, "the detour ran once and the game once");
}

// 3. A hot reload binds the same place again: same link, new detour
void scenario_reload_same_place() {
    std::puts("== 3 reload of the same place");
    gh::g_owners["c"] = 13;
    gh::Mod mod("c");
    D<3>::tag = '1';
    D<4>::tag = '2';
    check(mod.start([](const GreeneyeHost* h) { return D<3>::hook(h, g_game[3]); }), "generation 1 starts");
    const auto links = chain::chain_of(at(3));
    check(links.size() == 1 && order_labels(3) == "greeneye:c", "its hook is one link in the chain", order_labels(3));
    site3(1, 1);
    check(D<3>::calls == 1, "generation 1's detour runs");
    check(mod.reload([](const GreeneyeHost* h) { return D<4>::hook(h, g_game[3]); }), "generation 2 takes over");
    check(chain::chain_of(at(3)) == links, "the same link handle, in the same place");
    site3(1, 1);
    check(D<4>::calls == 1 && D<3>::calls == 1, "generation 2's detour runs, generation 1's does not any more");
    check(site3(2, 3) == want(3, 2, 3) + 1000 + 1 && g_real[3] == 3, "each call still runs the game once");
}

// 4. A reload hooks a place no generation hooked: a pass-through until the swap
void scenario_reload_new_place() {
    std::puts("== 4 reload with a new place");
    gh::g_owners["d"] = 14;
    gh::Mod mod("d");
    static uint64_t through = 0, wanted = 0;
    static int real_before = 0;
    D<5>::tag = '1';
    D<6>::tag = '2';
    D<7>::tag = '3';
    check(mod.start([](const GreeneyeHost* h) { return D<5>::hook(h, g_game[4]); }), "generation 1 starts");
    check(mod.reload([](const GreeneyeHost* h) {
              const bool a = D<6>::hook(h, g_game[4]), b = D<7>::hook(h, g_game[5]);
              // the new place, while generation 2 is still starting: nothing of it runs yet
              real_before = g_real[5];
              through = site5(2, 3);
              wanted = want(5, 2, 3) + 1;
              return a && b;
          }),
          "generation 2 takes over");
    check(through == wanted && g_real[5] == real_before + 1 && D<7>::calls == 0,
          "before the swap the new place passes straight through: the game once, the detour not", std::to_string(through));
    check(site5(2, 3) == wanted + 1000 && D<7>::calls == 1, "after the swap the detour runs");
    check(order_labels(5) == "greeneye:d", "the new place is a link of the mod", order_labels(5));
}

// 5. A start that does not finish revokes what it placed; an original a mod thread kept still works
void scenario_declined_start() {
    std::puts("== 5 declined start");
    gh::g_owners["e"] = 15;
    gh::Mod mod("e");
    static Fn kept = nullptr;
    D<8>::tag = 'x';
    check(!mod.start([](const GreeneyeHost* h) {
              D<8>::hook(h, g_game[6]);
              kept = D<8>::orig;
              return false;
          }),
          "the mod's start returns false: declined");
    check(order_labels(6).empty(), "the link it placed is revoked", order_labels(6));
    const int real = g_real[6];
    check(kept && kept(2, 3) == want(6, 2, 3) && g_real[6] == real + 1, "an original a thread kept still reaches the game, once");
    check(site6(2, 3) == want(6, 2, 3) + 1 && D<8>::calls == 0, "the function runs as the game made it, the detour never");
}

// 6. Order: newest first
void scenario_ordering() {
    std::puts("== 6 ordering");
    gh::g_owners["f1"] = 16;
    gh::g_owners["f2"] = 17;
    gh::g_owners[""] = 18;
    gh::Mod first("f1"), second("f2");
    D<9>::tag = 'A';
    D<10>::tag = 'B';
    D<11>::tag = '1';
    D<12>::tag = '2';
    check(first.start([](const GreeneyeHost* h) { return D<9>::hook(h, g_game[7]); }) &&
              second.start([](const GreeneyeHost* h) { return D<10>::hook(h, g_game[7]); }),
          "two mods hook one function");
    {
        std::lock_guard lock(g_trace_mutex);
        g_trace.clear();
    }
    site7(1, 1);
    check(g_trace == "BA", "the newer mod's detour runs first", g_trace);
    check(order_labels(7) == "greeneye:f2,greeneye:f1", "chain: newest first", order_labels(7));

    gh::g_owners["g"] = 19;
    gh::Mod twice("g");
    check(twice.start([](const GreeneyeHost* h) { return D<11>::hook(h, g_game[8]) && D<12>::hook(h, g_game[8]); }),
          "one mod hooks one function twice");
    {
        std::lock_guard lock(g_trace_mutex);
        g_trace.clear();
    }
    site8(1, 1);
    check(g_trace == "21", "the mod's second hook runs before its first", g_trace);

    // the loader's own safe point on the UI loop: after every mod started, and the newest, so it runs first
    gh::g_owners["h"] = 20;
    gh::Mod ui("h");
    D<13>::tag = 'u';
    D<13>::token = nullptr;
    check(ui.start([](const GreeneyeHost* h) {
              D<13>::token = h->token;
              D<13>::orig = reinterpret_cast<Fn>(h->hook(reinterpret_cast<uint8_t*>(&game_ui_loop),
                                                         reinterpret_cast<void*>(&D<13>::fn), 13, nullptr, 0));
              return D<13>::orig != nullptr;
          }),
          "a mod hooks the UI loop");
    hot::InstallSafePoint();
    check(order_labels(reinterpret_cast<uintptr_t>(&game_ui_loop)) == "greeneye:loader,greeneye:h",
          "the loader's safe point is the newest link: it runs first", order_labels(reinterpret_cast<uintptr_t>(&game_ui_loop)));
}

// 7. Where Greeneye's own jump stays
void scenario_fallbacks() {
    std::puts("== 7 fallbacks keep Greeneye's own jump");
    // an address inside a function
    gh::g_owners["i"] = 21;
    {
        gh::Mod mod("i");
        const auto inside = reinterpret_cast<uintptr_t>(&game_never) + 16;
        D<14>::tag = 'i';
        check(mod.start([](const GreeneyeHost* h) { return D<14>::hook(h, reinterpret_cast<uint8_t*>(&game_never) + 16); }),
              "a hook inside a function starts");
        check(bytes_are_jump(inside) && order_labels(inside).empty(), "it is Greeneye's own jump, no link");
    }
    // a prologue that is not the game's bytes
    gh::g_owners["j"] = 22;
    {
        P<9>::install(at(9));
        static uint8_t other[12];
        std::memcpy(other, g_game[9], 12);
        other[11] ^= 0x90;  // not the file's bytes: a rewrite of the prologue Kiln's trampoline would drop
        gh::Mod mod("j");
        D<15>::tag = 'j';
        const uint32_t over = stats_now().foreign_over;
        check(mod.start([](const GreeneyeHost* h) { return D<15>::hook(h, g_game[9], other, 12); }), "a hook with another prologue starts");
        chain::check_foreign();
        check(order_labels(9) == "kiln/probe" && stats_now().foreign_over == over + 1,
              "it keeps Greeneye's own jump over Kiln's detour (no link)", order_labels(9));
        check(site9(2, 3) != 0 && D<15>::calls == 1 && P<9>::calls == 1 && P<9>::caller != site_ret(9),
              "the detour runs once and Kiln's link runs behind it");
    }
    // the file's own bytes as the prologue chain like no prologue
    gh::g_owners["k"] = 23;
    {
        static uint8_t same[12];
        std::memcpy(same, g_text_file.data() + (at(10) - reinterpret_cast<uintptr_t>(g_text)), 12);
        gh::Mod mod("k");
        D<16>::tag = 'k';
        check(mod.start([](const GreeneyeHost* h) { return D<16>::hook(h, g_game[10], same, 12); }),
              "a hook with the game's own bytes as its prologue starts");
        check(order_labels(10) == "greeneye:k", "it is a link in the chain", order_labels(10));
    }
    // registry full, or only Kiln's reserve left: a new function keeps the own jump, one Kiln hooks already is chained
    gh::g_owners["l"] = 24;
    {
        P<11>::install(at(11));
        gh::Mod mod("l");
        D<17>::tag = 'l';
        g_pad_targets = 495;  // 512 - 17: within the 128 kept for Kiln
        check(mod.start([](const GreeneyeHost* h) { return D<17>::hook(h, g_game[11]) && D<17>::hook(h, g_game[12]); }),
              "a mod hooks one function Kiln hooks and one it does not, with the registry nearly full");
        g_pad_targets = 0;
        check(order_labels(11) == "greeneye:l,kiln/probe", "where Kiln has a detour already the hook is a link", order_labels(11));
        check(order_labels(12).empty() && bytes_are_jump(at(12)), "where it would take a new target slot: the own jump",
              order_labels(12));
        check(kgreeneye::logged("l: 1 hook(s) in Kiln's hook chain, 1 with Greeneye's own jump"),
              "the start says one hook is in the chain and one kept the own jump");
    }
    // the owner was revoked: the hook is refused and the start declined
    gh::g_owners["dead"] = kDeadOwner;
    {
        gh::Mod mod("dead");
        D<18>::tag = 'd';
        const uint8_t first = *g_game[13];
        check(!mod.start([](const GreeneyeHost* h) { return D<18>::hook(h, g_game[13]); }),
              "a hook whose owner was revoked refuses the start");
        check(*g_game[13] == first && order_labels(13).empty(), "nothing was written");
    }
}

// 8. redirectCall: the case the chain does not fix
void scenario_redirect_call() {
    std::puts("== 8 redirectCall (unchanged)");
    P<14>::install(at(14));
    gh::g_owners["m"] = 25;
    gh::Mod mod("m");
    D<19>::tag = 'm';
    check(mod.start([](const GreeneyeHost* h) {
              D<19>::token = h->token;
              D<19>::orig = reinterpret_cast<Fn>(h->redirectCall(site_call(14), reinterpret_cast<void*>(&D<19>::fn)));
              return D<19>::orig != nullptr;
          }),
          "the mod redirects the game's call");
    check(site14(2, 3) == want(14, 2, 3) + 1000 + 1 && D<19>::calls == 1 && P<14>::calls == 1, "the detour runs, then the function");
    const uintptr_t caller = P<14>::caller;
    check(caller != site_ret(14) && caller >= g_image_lo && caller < g_image_hi,
          "the Kiln link reads the mod's code as the caller (what the stack walk is for)");
}

// 9. Threads call the function while the hook is written and while a reload swaps. A reload swaps only at a moment when no
// thread is inside the mod's detour (hot.cpp "Leases"; nobody ever waits for it), so the callers pause now and then, as the
// game's threads do between frames: four that never leave the detour hold the reload back for as long as they run, and
// hotload.status then says so.
void scenario_threads() {
    std::puts("== 9 threads");
    gh::g_owners["n"] = 26;
    gh::Mod mod("n");
    D<20>::tag = '1';
    static std::atomic<bool> stop{false};
    static std::atomic<int> issued{0}, wrong{0};
    stop = false;
    issued = 0;
    wrong = 0;
    std::vector<std::thread> callers;
    for (int t = 0; t < 4; ++t)
        callers.emplace_back([] {
            for (unsigned n = 1; !stop; ++n) {
                if (n % 64 == 0) Sleep(1);
                const uint64_t v = site15(3, 4);
                if (v != want(15, 3, 4) + 1 && v != want(15, 3, 4) + 1001) ++wrong;
                ++issued;
            }
        });
    while (issued < 200) Sleep(1);
    const bool a = mod.start([](const GreeneyeHost* h) { return D<20>::hook(h, g_game[15]); });
    const int first = issued;
    while (issued < first + 300) Sleep(1);
    D<21>::tag = '2';
    const bool b = mod.reload([](const GreeneyeHost* h) { return D<21>::hook(h, g_game[15]); });
    const int second = issued;
    while (issued < second + 300) Sleep(1);
    stop = true;
    for (auto& t : callers) t.join();
    check(a && b, "the mod starts and reloads while four threads call the function",
          mod.mod->waitReason ? mod.mod->waitReason : "");
    check(g_real[15] == issued.load(), "every call ran the game's function once", std::to_string(g_real[15].load()) + " vs " +
                                                                                   std::to_string(issued.load()));
    check(wrong == 0, "every call gave the game's value, with or without a detour's", std::to_string(wrong.load()));
    check(D<20>::calls > 0 && D<21>::calls > 0 && D<20>::calls + D<21>::calls <= issued.load(),
          "both generations' detours ran for some of the calls, never more than the calls",
          std::to_string(D<20>::calls.load()) + " + " + std::to_string(D<21>::calls.load()));
}

// ---------------------------------------------------------------------------------------------------------------------
// 10.. Calls a Kiln hook holds (docs/kiln/engines/greeneye.md "A call Kiln hooks too"): a Kiln mid link on the game's call
// itself, as ui.itemViewerWindow#place and ui.backpackScreen#collectSlots, and a Greeneye mod that redirects that call.

// The Kiln link: counts, notes the first argument it saw, and marks the trace.
template <int K>
struct M {
    static inline KilnHandle handle = 0;
    static inline std::atomic<int> calls{0};
    static inline std::atomic<uint64_t> rcx{0};
    static void KILN_CALL fn(KilnRegisters* regs, void*) {
        ++calls;
        rcx = regs->rcx;
        std::lock_guard lock(g_trace_mutex);
        g_trace += 'K';
    }
    static bool install(uintptr_t target) {
        chain::Order o;
        o.label = "kiln/tap";
        return chain::install_mid(1, target, o, &fn, nullptr, &handle) == KILN_OK;
    }
    static bool install(const uint8_t* target) { return install(reinterpret_cast<uintptr_t>(target)); }
};

// GreeneyeModStart's redirectCall of `call` to D<K>.
template <int K>
bool redirect(const GreeneyeHost* h, uint8_t* call) {
    D<K>::token = h->token;
    D<K>::orig = reinterpret_cast<Fn>(h->redirectCall(call, reinterpret_cast<void*>(&D<K>::fn)));
    return D<K>::orig != nullptr;
}
using Bytes = std::array<uint8_t, 5>;
Bytes live5(const uint8_t* p) {
    Bytes b;
    std::memcpy(b.data(), p, b.size());
    return b;
}
Bytes file5(const uint8_t* p) {
    Bytes b;
    std::memcpy(b.data(), g_text_file.data() + (p - g_text), b.size());
    return b;
}
Bytes read5(const uint8_t* p) {  // what a mod's host->read gives
    Bytes b{};
    hot::ReadForTest(p, b.data(), b.size());
    return b;
}
std::string hex5(const Bytes& b) {
    char text[24];
    std::snprintf(text, sizeof text, "%02x %02x %02x %02x %02x", b[0], b[1], b[2], b[3], b[4]);
    return text;
}
// Calls site K and checks: the game ran once, the value is its own plus 1000 a detour, and the trace.
template <int K>
void call_site_check(const char* what, const std::string& trace, int detours) {
    {
        std::lock_guard lock(g_trace_mutex);
        g_trace.clear();
    }
    const int real = g_real[K];
    const uint64_t v = g_site[K](2, 3);
    std::string got;
    {
        std::lock_guard lock(g_trace_mutex);
        got = g_trace;
    }
    check(v == want(K, 2, 3) + 1000u * detours + 1 && g_real[K] == real + 1 && got == trace, what,
          "ran " + got + ", the game " + std::to_string(g_real[K] - real) + " time(s)");
}
// hooks.json names `owner` as redirecting the call of the target at `site`.
bool named_on(const uint8_t* site, const std::string& owner) {
    const auto doc = nlohmann::json::parse(chain::map_text({}, "test"));
    char rva[32];
    std::snprintf(rva, sizeof rva, "0x%llx", static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(site) - g_image_lo));
    for (const auto& t : doc["targets"])
        if (t["rva"].is_string() && t["rva"].get<std::string>() == rva && t.contains("callRedirects"))
            for (const auto& o : t["callRedirects"])
                if (o.get<std::string>() == owner) return true;
    return false;
}
bool kiln_logged(const std::string& part, const std::string& also) {
    std::lock_guard lock(g_log_mutex);
    for (const auto& l : g_log)
        if (l.find(part) != std::string::npos && l.find(also) != std::string::npos) return true;
    return false;
}

// 10. Kiln's link is on the call first (the report: Wayfarer 0.2.0), then the mod redirects it
void scenario_held_kiln_first() {
    std::puts("== 10 a call Kiln holds: Kiln first");
    uint8_t* const call = site_call(21);
    check(M<21>::install(call) && *call == 0xE9, "a Kiln mid link is on the game's call");
    const Bytes held = live5(call);
    gh::g_owners["p"] = 31;
    gh::Mod mod("p");
    D<30>::tag = 'P';
    check(mod.start([](const GreeneyeHost* h) { return redirect<30>(h, site_call(21)); }), "the mod redirects the call");
    check(D<30>::orig == reinterpret_cast<Fn>(at(21)), "what it calls on is the game's function");
    call_site_check<21>("Kiln's link runs, then the call goes to the detour, then the game", "KP", 1);
    check(M<21>::rcx == 2, "Kiln's link reads the call's arguments", std::to_string(M<21>::rcx.load()));
    check(live5(call) == held, "nothing was written into Kiln's jump", hex5(live5(call)));
    check(read5(call) == file5(call), "read gives the game's bytes", hex5(read5(call)));
    // every stand-in's call has the same bytes, so the file's own pattern is ambiguous; Kiln's jump here is one of a kind
    char pattern[24];
    std::snprintf(pattern, sizeof pattern, "%02X %02X %02X %02X %02X", held[0], held[1], held[2], held[3], held[4]);
    check(hot::FindForTest(pattern) == nullptr, "find does not see Kiln's jump: it reads the file's code", pattern);
    check(named_on(call, "greeneye:p"), "hooks.json names the mod on the site");
    check(kiln_logged("greeneye:p", "kiln/tap"), "kiln.log says the mod redirects the call behind Kiln's hook");
    check(kgreeneye::logged("p: 1 call(s) redirected behind a Kiln hook"), "the start says so");

    D<31>::tag = 'Q';
    check(mod.reload([](const GreeneyeHost* h) { return redirect<31>(h, site_call(21)); }), "the mod reloads");
    check(D<31>::orig == D<30>::orig, "the new generation calls on the same place");
    call_site_check<21>("the new generation's detour runs", "KQ", 1);
    check(!mod.reload([](const GreeneyeHost* h) {
              redirect<30>(h, site_call(21));
              return false;
          }),
          "a reload that does not start is declined");
    call_site_check<21>("the generation before keeps running", "KQ", 1);

    check(chain::revoke(M<21>::handle) == KILN_OK && chain::chain_of(reinterpret_cast<uintptr_t>(call)).empty(),
          "every Kiln link on the call is removed");
    call_site_check<21>("the redirect stays without them", "Q", 1);
    check(M<21>::install(call), "the Kiln link is added again");
    call_site_check<21>("both run again", "KQ", 1);
    chain::revoke_owner(31);
    call_site_check<21>("revoking the mod's owner leaves its redirect", "KQ", 1);
    check(live5(call) == held, "Kiln's jump is as it was", hex5(live5(call)));
}

// 11. The mod redirects first, Kiln's link comes later
void scenario_held_mod_first() {
    std::puts("== 11 a call Kiln holds: the mod first");
    uint8_t* const call = site_call(22);
    gh::g_owners["q"] = 32;
    gh::Mod mod("q");
    D<32>::tag = 'P';
    check(mod.start([](const GreeneyeHost* h) { return redirect<32>(h, site_call(22)); }) && *call == 0xE8,
          "the mod redirects the call");
    check(M<22>::install(call) && *call == 0xE9, "Kiln's mid link takes the redirected call");
    const Bytes held = live5(call);
    call_site_check<22>("Kiln's link runs, then the detour, then the game", "KP", 1);
    check(read5(call) == file5(call), "read gives the game's bytes under Kiln's jump", hex5(read5(call)));
    check(named_on(call, "greeneye:q"), "hooks.json names the mod on the site");
    D<33>::tag = 'Q';
    check(mod.reload([](const GreeneyeHost* h) { return redirect<33>(h, site_call(22)); }), "the mod reloads");
    call_site_check<22>("the new generation's detour runs", "KQ", 1);
    check(live5(call) == held, "the reload wrote nothing into Kiln's jump", hex5(live5(call)));
}

// 12. Two mods redirect one call, with and without a Kiln link, in every order; the newer mod runs first
template <int Site, int A, int B, int A2>
void two_mods(const char* order, char a_id, char b_id) {
    const std::string name = std::string("order ") + order;
    std::printf("-- %s\n", name.c_str());
    static const std::string ida(1, a_id), idb(1, b_id);
    gh::g_owners[ida] = 100 + Site * 2;
    gh::g_owners[idb] = 101 + Site * 2;
    gh::Mod first(ida.c_str()), second(idb.c_str());
    D<A>::tag = 'a';
    D<B>::tag = 'b';
    D<A2>::tag = 'c';
    bool kiln = false;
    for (const char* step = order; *step; ++step) {
        if (*step == 'K') {
            kiln = true;
            check(M<Site>::install(site_call(Site)), (name + ": Kiln's link").c_str());
        } else if (*step == 'A') {
            check(first.start([](const GreeneyeHost* h) { return redirect<A>(h, site_call(Site)); }),
                  (name + ": the first mod").c_str());
        } else {
            check(second.start([](const GreeneyeHost* h) { return redirect<B>(h, site_call(Site)); }),
                  (name + ": the second mod").c_str());
        }
    }
    const std::string k = kiln ? "K" : "";
    call_site_check<Site>((name + ": both detours and the game once").c_str(), k + "ba", 2);
    check(first.reload([](const GreeneyeHost* h) { return redirect<A2>(h, site_call(Site)); }),
          (name + ": the first mod reloads").c_str());
    call_site_check<Site>((name + ": its new detour, behind the second mod's").c_str(), k + "bc", 2);
    check(second.reload([](const GreeneyeHost* h) { return redirect<B>(h, site_call(Site)); }),
          (name + ": the second mod reloads").c_str());
    call_site_check<Site>((name + ": both still run").c_str(), k + "bc", 2);
    check(read5(site_call(Site)) == file5(site_call(Site)), (name + ": read gives the game's bytes").c_str(),
          hex5(read5(site_call(Site))));
    if (kiln)
        check(named_on(site_call(Site), "greeneye:" + ida) && named_on(site_call(Site), "greeneye:" + idb),
              (name + ": hooks.json names both").c_str());
}
void scenario_held_two_mods() {
    std::puts("== 12 two mods on one call");
    two_mods<23, 34, 35, 36>("KAB", 'r', 's');
    two_mods<24, 37, 38, 39>("AKB", 't', 'u');
    two_mods<25, 40, 41, 42>("ABK", 'v', 'w');
    two_mods<26, 43, 44, 45>("AB", 'x', 'y');
}

// 13. Only a real call rel32 at exactly that address: everything else is refused, with a line that names who holds it
void scenario_held_refusals() {
    std::puts("== 13 refusals");
    auto* const mov = reinterpret_cast<uint8_t*>(&game_cover_mov);
    auto* const covered = reinterpret_cast<uint8_t*>(&game_cover_call);
    auto* const after = reinterpret_cast<uint8_t*>(&game_cover_after);
    check(M<29>::install(mov), "a Kiln link just before a call takes the call with it");
    const Bytes under = live5(covered);
    gh::g_owners["z1"] = 61;
    {
        gh::Mod mod("z1");
        D<46>::tag = 'z';
        check(!mod.start([](const GreeneyeHost* h) { return redirect<46>(h, reinterpret_cast<uint8_t*>(&game_cover_call)); }),
              "a call inside what Kiln's jump replaced is refused");
        check(live5(covered) == under, "nothing was written", hex5(live5(covered)));
        check(kiln_logged("greeneye:z1 cannot redirect a call", "kiln/tap"), "kiln.log names who holds the place");
        check(kgreeneye::logged("z1: cannot redirect the call"), "and the loader's line names the mod");
    }
    check(M<28>::install(after), "a Kiln link on an instruction that is no call");
    const Bytes jump = live5(after);
    gh::g_owners["z2"] = 62;
    {
        gh::Mod mod("z2");
        check(!mod.start([](const GreeneyeHost* h) { return redirect<46>(h, reinterpret_cast<uint8_t*>(&game_cover_after)); }),
              "redirecting it is refused");
        check(live5(after) == jump && kiln_logged("greeneye:z2 cannot redirect a call", "kiln/tap"), "nothing written, named");
    }
    gh::g_owners["z3"] = 63;
    {
        gh::Mod mod("z3");
        check(!mod.start([](const GreeneyeHost* h) { return redirect<46>(h, reinterpret_cast<uint8_t*>(&game_never) + 16); }),
              "a place where the game has no call is refused");
        check(kgreeneye::logged("z3: cannot redirect the call") && kgreeneye::logged("the game's own code has no call there"),
              "and the loader's line says so");
    }
    {
        std::lock_guard lock(g_trace_mutex);
        g_trace.clear();
    }
    const int real = g_real[29];
    check(game_cover_site(2, 3) == want(29, 2, 3) + 1 && g_real[29] == real + 1 && D<46>::calls == 0,
          "the site runs as the game made it");
}

// 14. Threads call the site while the redirect goes in behind Kiln's link and while a reload swaps
void scenario_held_threads() {
    std::puts("== 14 threads on a call Kiln holds");
    check(M<27>::install(site_call(27)), "a Kiln mid link is on the call");
    gh::g_owners["o"] = 64;
    gh::Mod mod("o");
    D<47>::tag = '1';
    D<48>::tag = '2';
    static std::atomic<bool> stop{false};
    static std::atomic<int> issued{0}, wrong{0};
    stop = false;
    issued = 0;
    wrong = 0;
    const int real = g_real[27], taps = M<27>::calls;
    std::vector<std::thread> callers;
    for (int t = 0; t < 4; ++t)
        callers.emplace_back([] {
            while (!stop) {
                const uint64_t v = site27(3, 4);
                if (v != want(27, 3, 4) + 1 && v != want(27, 3, 4) + 1001) ++wrong;
                ++issued;
            }
        });
    while (issued < 200) Sleep(1);
    const bool a = mod.start([](const GreeneyeHost* h) { return redirect<47>(h, site_call(27)); });
    const int first = issued;
    while (issued < first + 300) Sleep(1);
    const bool b = mod.reload([](const GreeneyeHost* h) { return redirect<48>(h, site_call(27)); });
    const int second = issued;
    while (issued < second + 300) Sleep(1);
    stop = true;
    for (auto& t : callers) t.join();
    check(a && b, "the mod starts and reloads while four threads call the site");
    check(g_real[27] - real == issued.load() && M<27>::calls - taps == issued.load() && wrong == 0,
          "every call ran Kiln's link and the game once, with the game's value",
          std::to_string(g_real[27] - real) + " game, " + std::to_string(M<27>::calls - taps) + " link, " +
              std::to_string(issued.load()) + " calls, " + std::to_string(wrong.load()) + " wrong");
    check(D<47>::calls > 0 && D<48>::calls > 0, "both generations' detours ran",
          std::to_string(D<47>::calls.load()) + " + " + std::to_string(D<48>::calls.load()));
}

// 15. Kiln hooks the call while the mod is still starting (after its redirectCall, before anything is written)
void scenario_held_during_start() {
    std::puts("== 15 Kiln takes the call while the mod starts");
    uint8_t* const call = site_call(28);
    gh::g_owners["y1"] = 65;
    gh::Mod mod("y1");
    D<49>::tag = 'P';
    static Bytes held;
    check(mod.start([](const GreeneyeHost* h) {
              if (!redirect<49>(h, site_call(28)) || !M<20>::install(site_call(28))) return false;
              held = live5(site_call(28));
              return true;
          }),
          "the mod starts");
    check(live5(call) == held, "the plugin wrote nothing into Kiln's jump", hex5(live5(call)));
    call_site_check<28>("Kiln's link runs, then the detour, then the game", "KP", 1);
    check(named_on(call, "greeneye:y1"), "hooks.json names the mod on the site");
}
// 16. The registry no longer answers for the mod between its redirectCall and the write (its Kiln owner was revoked):
// the mod does not start, and nothing goes into Kiln's jump
void scenario_held_owner_gone() {
    std::puts("== 16 the mod's owner goes while it starts");
    uint8_t* const call = site_call(30);
    check(M<30>::install(call) && *call == 0xE9, "a Kiln mid link is on the call");
    const Bytes held = live5(call);
    gh::g_owners["g1"] = 66;
    gh::Mod mod("g1");
    D<50>::tag = 'P';
    check(!mod.start([](const GreeneyeHost* h) {
              if (!redirect<50>(h, site_call(30))) return false;
              gh::g_owners["g1"] = kDeadOwner;
              return true;
          }),
          "the mod does not start");
    const bool same = live5(call) == held;
    check(same, "nothing was written into Kiln's jump", hex5(live5(call)));
    if (same) call_site_check<30>("Kiln's link and the game run", "K", 0);  // else the call would jump anywhere
    gh::Mod late("g1");
    check(!late.start([](const GreeneyeHost* h) { return redirect<50>(h, site_call(30)); }),
          "and a redirectCall under a revoked owner is refused");
    if (live5(call) == held) call_site_check<30>("the call runs on as it was", "K", 0);
}

// 17. A mod redirects the held call twice in one start (as Auto Loot hooks one place twice): the second runs first
void scenario_held_twice() {
    std::puts("== 17 one mod redirects a held call twice");
    uint8_t* const call = site_call(31);
    check(M<31>::install(call), "a Kiln mid link is on the call");
    const Bytes held = live5(call);
    gh::g_owners["g2"] = 67;
    gh::Mod mod("g2");
    D<51>::tag = 'a';
    D<52>::tag = 'b';
    check(mod.start([](const GreeneyeHost* h) { return redirect<51>(h, site_call(31)) && redirect<52>(h, site_call(31)); }),
          "the mod starts");
    call_site_check<31>("Kiln's link, both detours and the game run", "Kba", 2);
    check(mod.reload([](const GreeneyeHost* h) { return redirect<51>(h, site_call(31)) && redirect<52>(h, site_call(31)); }),
          "the mod reloads");
    call_site_check<31>("both run again, once each", "Kba", 2);
    check(mod.reload([](const GreeneyeHost* h) { return redirect<51>(h, site_call(31)); }), "a reload takes it only once");
    call_site_check<31>("the other passes through", "Ka", 1);
    check(live5(call) == held, "Kiln's jump is as it was", hex5(live5(call)));
}

// 18. Kiln hooks the call at the last moment: after the loader asked who holds it, before it writes
void scenario_held_race() {
    std::puts("== 18 Kiln takes the call between the loader's question and its write");
    uint8_t* const call = site_call(32);
    gh::g_owners["g3"] = 68;
    gh::Mod mod("g3");
    D<53>::tag = 'P';
    check(mod.start([](const GreeneyeHost* h) {
              if (!redirect<53>(h, site_call(32))) return false;
              gh::g_after_ask = [](uintptr_t) { M<32>::install(site_call(32)); };
              return true;
          }),
          "the mod starts all the same");
    check(*call == 0xE9 && !gh::g_after_ask, "Kiln's link is on the call");
    call_site_check<32>("Kiln's link runs, then the detour, then the game", "KP", 1);
}

// 19. A Kiln handler that sends the game past the call (regs->rip): the mod's detour is not called either
void KILN_CALL skip_call(KilnRegisters* regs, void*) {
    regs->rax = 500;
    regs->rip = reinterpret_cast<uintptr_t>(site_call(33)) + 5;
}
void scenario_held_skip() {
    std::puts("== 19 a Kiln handler skips the held call");
    chain::Order o;
    o.label = "kiln/skip";
    KilnHandle handle = 0;
    check(chain::install_mid(1, reinterpret_cast<uintptr_t>(site_call(33)), o, &skip_call, nullptr, &handle) == KILN_OK,
          "a Kiln link that skips the call");
    gh::g_owners["g4"] = 69;
    gh::Mod mod("g4");
    D<54>::tag = 'P';
    check(mod.start([](const GreeneyeHost* h) { return redirect<54>(h, site_call(33)); }), "the mod redirects it");
    const int real = g_real[33];
    check(site33(2, 3) == 501 && g_real[33] == real && D<54>::calls == 0, "neither the detour nor the game runs");
    chain::revoke(handle);
    call_site_check<33>("without that link both run", "P", 1);
}

// 20. What the called function is given and what the game gets back: the same without a hook, with Kiln's link, and with
// the redirect behind it (registers, flags, xmm, the stack pointer and the stack arguments)
bool same_regs(const RegsSeen& a, const RegsSeen& b, std::string* where) {
    constexpr uint64_t kFlags = 0xCD5;  // CF PF AF ZF SF DF OF
    for (int i = 0; i < 16; ++i)
        if (a.gpr[i] != b.gpr[i]) return *where = "register " + std::to_string(i), false;
    for (int i = 0; i < 16; ++i)
        if (std::memcmp(a.xmm[i], b.xmm[i], 16)) return *where = "xmm" + std::to_string(i), false;
    if ((a.flags & kFlags) != (b.flags & kFlags)) return *where = "flags", false;
    if (a.arg5 != b.arg5 || a.arg6 != b.arg6) return *where = "a stack argument", false;
    return true;
}
bool has_unwind_data(uintptr_t at) {
    DWORD64 image = 0;
    return RtlLookupFunctionEntry(at, &image, nullptr) != nullptr;
}
__declspec(noinline) void run_regs(RegsSeen* in, RegsSeen* after) {
    game_regs_site();
    *in = g_regs_in;
    *after = g_regs_after;
}
void scenario_held_registers() {
    std::puts("== 20 registers, flags and stack across a held call");
    for (int i = 0; i < 16; ++i)
        for (int b = 0; b < 16; ++b) g_regs_xmm[i][b] = static_cast<uint8_t>(i * 16 + b + 1);
    auto* const call = reinterpret_cast<uint8_t*>(&game_regs_call);
    RegsSeen in[3], after[3];
    std::string where;
    run_regs(&in[0], &after[0]);
    check(in[0].ret == reinterpret_cast<uintptr_t>(call) + 5 && in[0].gpr[7] % 16 == 8 && in[0].arg5 == 0x5555,
          "the probe calls as the game does");
    check(M<34>::install(call), "a Kiln mid link is on the call");
    run_regs(&in[1], &after[1]);
    check(same_regs(in[0], in[1], &where) && same_regs(after[0], after[1], &where), "nothing differs with Kiln's link", where);
    gh::g_owners["g5"] = 70;
    gh::Mod mod("g5");
    check(mod.start([](const GreeneyeHost* h) {
              g_regs_next = h->redirectCall(reinterpret_cast<uint8_t*>(&game_regs_call), reinterpret_cast<void*>(&game_regs_detour));
              return g_regs_next != nullptr;
          }),
          "the mod redirects it");
    run_regs(&in[2], &after[2]);
    check(g_regs_detours == 1, "the detour ran");
    check(same_regs(in[0], in[2], &where), "the function is given the same registers, flags and stack", where);
    check(same_regs(after[0], after[2], &where), "and the game gets the same back", where);
    // What a stack walk finds at the return address: no unwind data, with Kiln's link alone as with the redirect
    check(!has_unwind_data(in[1].ret) && !has_unwind_data(in[2].ret) && in[1].ret != in[2].ret,
          "the return address is Kiln's own code without unwind data in both");
}

// 21. The game's function raises an exception behind the redirect: the mod's detour can catch it, and the site runs on
__declspec(noinline) uint64_t game_raises(uint64_t a, uint64_t b) {
    ++g_real[47];
    if (a == 9) RaiseException(0xE0004B49, 0, 0, nullptr);
    return touch(a + b) + 34;
}
__declspec(noinline) uint64_t site_raises(uint64_t a, uint64_t b) { return game_raises(a, b) + 1; }
uint8_t* g_raises_call = nullptr;
Fn g_raises_next = nullptr;
uint64_t catches(uint64_t a, uint64_t b) {
    __try {
        return g_raises_next(a, b);
    } __except (GetExceptionCode() == 0xE0004B49 ? EXCEPTION_EXECUTE_HANDLER : EXCEPTION_CONTINUE_SEARCH) {
        return 77;
    }
}
void scenario_held_exception() {
    std::puts("== 21 an exception behind a held call");
    const auto* p = reinterpret_cast<const uint8_t*>(&site_raises);
    for (size_t i = 0; i < 64 && !g_raises_call; ++i) {
        int32_t rel;
        std::memcpy(&rel, p + i + 1, 4);
        if (p[i] == 0xE8 && p + i + 5 + rel == reinterpret_cast<const uint8_t*>(&game_raises)) g_raises_call = const_cast<uint8_t*>(p + i);
    }
    check(g_raises_call && M<35>::install(g_raises_call), "a Kiln mid link is on the call");
    gh::g_owners["g6"] = 71;
    gh::Mod mod("g6");
    check(mod.start([](const GreeneyeHost* h) {
              g_raises_next = reinterpret_cast<Fn>(h->redirectCall(g_raises_call, reinterpret_cast<void*>(&catches)));
              return g_raises_next != nullptr;
          }),
          "the mod redirects it");
    check(site_raises(9, 1) == 78 && site_raises(9, 2) == 78, "the detour catches what the game's function raises");
    check(site_raises(2, 3) == ((2 + 3) ^ 0x5A5Aull) + 34 + 1, "and the next call runs as before");
}

// 22. Four threads make the call while Kiln's link goes and comes back and a second mod joins: no call is lost or run
// twice, and from the moment a mod's redirect is in, every call goes through it
void scenario_held_churn() {
    std::puts("== 22 Kiln's link goes and comes under threads that make the call");
    uint8_t* const call = site_call(34);
    const auto site = reinterpret_cast<uintptr_t>(call);
    check(M<36>::install(call), "a Kiln mid link is on the call");
    gh::g_owners["h1"] = 72;
    gh::g_owners["h2"] = 73;
    gh::Mod one("h1"), two("h2");
    D<55>::tag = '1';
    D<56>::tag = '2';
    check(one.start([](const GreeneyeHost* h) { return redirect<55>(h, site_call(34)); }), "a mod redirects it");
    uintptr_t now = 0;
    check(chain::redirect_call(1, site, 0, 0, &now) == KILN_OK && now != at(34), "asked, the registry names the mod's thunk");
    const uintptr_t thunk = now;
    check(chain::redirect_call(1, site, at(34), at(1), &now) == KILN_ERR_UNAVAILABLE && now == thunk,
          "a redirect from what the call no longer goes to is refused");
    check(chain::redirect_call(1, site, 0, at(1), &now) == KILN_ERR_INVALID_ARGUMENT, "so is one that names no from");
    check(chain::redirect_call(72, site, at(34), thunk, &now) == KILN_OK && now == thunk, "the same redirect again changes nothing");
    static std::atomic<bool> stop{false};
    static std::atomic<int> issued{0}, wrong{0};
    stop = false;
    issued = 0;
    wrong = 0;
    const int real = g_real[34], first = D<55>::calls;
    std::vector<std::thread> callers;
    for (int t = 0; t < 4; ++t)
        callers.emplace_back([] {
            for (unsigned n = 1; !stop; ++n) {
                if (n % 64 == 0) Sleep(1);
                const uint64_t v = site34(3, 4);
                if (v != want(34, 3, 4) + 1001 && v != want(34, 3, 4) + 2001) ++wrong;
                ++issued;
            }
        });
    while (issued < 200) Sleep(1);
    bool ok = true, joined = false;
    for (int i = 0; i < 400; ++i) {
        ok = chain::revoke(M<36>::handle) == KILN_OK && M<36>::install(site_call(34)) && ok;
        if (i == 200) joined = two.start([](const GreeneyeHost* h) { return redirect<56>(h, site_call(34)); });
    }
    const int after = issued;
    while (issued < after + 300) Sleep(1);
    stop = true;
    for (auto& t : callers) t.join();
    check(ok && joined, "the link goes and comes back 400 times, a second mod joins in between");
    check(g_real[34] - real == issued && D<55>::calls - first == issued && wrong == 0,
          "every call ran the first mod's detour and the game once",
          std::to_string(g_real[34] - real) + " game, " + std::to_string(D<55>::calls - first) + " detour, " +
              std::to_string(issued.load()) + " calls, " + std::to_string(wrong.load()) + " wrong");
    check(D<56>::calls > 0 && D<56>::calls < issued, "the second mod's ran from when it joined", std::to_string(D<56>::calls.load()));
    call_site_check<34>("in the end all three run", "K21", 2);
}
}  // namespace

int main(int argc, char** argv) {
    const std::string only = argc > 1 ? argv[1] : "";
    auto* base = reinterpret_cast<uint8_t*>(GetModuleHandleW(nullptr));
    const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS*>(base + reinterpret_cast<const IMAGE_DOS_HEADER*>(base)->e_lfanew);
    g_image_lo = reinterpret_cast<uintptr_t>(base);
    g_image_hi = g_image_lo + nt->OptionalHeader.SizeOfImage;
    size_t text_size = 0;
    if (!hot::TextSection(g_text, text_size)) return std::puts("FAIL no .text"), 1;
    g_text_file.assign(g_text, g_text + text_size);  // before any hook

    chain::Env env;
    env.owner_name = &owner_name;
    env.owner_alive = &owner_alive;
    env.file_bytes = &file_bytes;
    env.image_lo = g_image_lo;
    env.image_hi = g_image_hi;
    uintptr_t now = 1;
    check(chain::redirect_call(1, g_image_lo + 0x1000, 0, 0, &now) == KILN_ERR_NOT_FOUND && now == 0,
          "before the registry runs no Kiln hook holds a call");
    if (!chain::init(env)) return std::puts("FAIL the registry engine did not initialise"), 1;
    hot::Init(kGreeneyeClient, L"", true, &code_reader, 65536);
    gh::wire(&g_hooks_table);
    // every scenario's mods start before the reload watcher would: Poll works from now on
    hot::g_starting = false;

    const struct {
        const char* name;
        void (*run)();
    } scenarios[] = {{"kiln-first", scenario_kiln_first},     {"greeneye-first", scenario_greeneye_first},
                     {"reload-same", scenario_reload_same_place}, {"reload-new", scenario_reload_new_place},
                     {"declined", scenario_declined_start},   {"ordering", scenario_ordering},
                     {"fallbacks", scenario_fallbacks},       {"redirect", scenario_redirect_call},
                     {"threads", scenario_threads},             {"held-kiln-first", scenario_held_kiln_first},
                     {"held-mod-first", scenario_held_mod_first}, {"held-two-mods", scenario_held_two_mods},
                     {"held-refusals", scenario_held_refusals}, {"held-threads", scenario_held_threads},
                     {"held-during-start", scenario_held_during_start},
                     {"held-owner-gone", scenario_held_owner_gone}, {"held-twice", scenario_held_twice},
                     {"held-race", scenario_held_race},         {"held-skip", scenario_held_skip},
                     {"held-registers", scenario_held_registers}, {"held-exception", scenario_held_exception},
                     {"held-churn", scenario_held_churn}};
    for (int k = 21; k <= 34; ++k) site_call(k);
    for (const auto& s : scenarios)
        if (only.empty() || only == s.name) s.run();
    {
        std::lock_guard lock(g_log_mutex);
        for (const auto& l : g_log)
            if (l[0] == 'E') std::printf("  unexpected kiln.log: %s\n", l.c_str()), ++g_fail;
    }
    std::printf("%d passed, %d failed\n", g_pass, g_fail);
    std::puts(g_fail ? "FAILED" : "all passed");
    std::fflush(stdout);
    return g_fail ? 1 : 0;
}
