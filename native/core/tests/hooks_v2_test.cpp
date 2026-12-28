// SPDX-License-Identifier: MIT
// kiln.hooks v2 under Wine, no game: the real service (hooks.cpp), registry engine (hooks_chain.cpp), static machine
// code (hooks_chain_asm.cpp) and SEH helpers, with the core's logging, sigdb and owner registry replaced by stubs.
//
// The "game" is the exe's own `.game` section: compiled functions with the signatures the tests need, and a few
// hand-assembled ones whose instruction boundaries are known (the stand-in foreign hooker and the mid hooks need
// them). The exe's other code (the handlers, the foreign hooker) plays "another module".
//
//   native/core/tests/test-hooks-v2.sh            (builds hooks_v2_test.exe, runs it twice: caller-table slot < 64
//                                                  and >= 64 [TlsExpansionSlots])
#include <windows.h>

#include <intrin.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <functional>
#include <map>
#include <memory>
#include <mutex>
#include <set>
#include <string>
#include <thread>
#include <vector>

#include "kiln_hook.hpp"
#include "common.h"
#include "image.h"
#include "log.h"
#include "nlohmann/json.hpp"
#include "safetyhook.hpp"
#include "registry.h"
#include "services/hooks_chain.h"
#include "services/hooks_code.h"
#include "services/hooks_internal.h"
#include "services/kiln_hooks.h"
#include "hooks_protect_internal.h"
#include "services/service.h"
#include "sigdb.h"
#include "tick.h"

using json = nlohmann::json;
namespace chain = kiln::hooks::chain;

// ---------------------------------------------------------------------------------------------------------------------
// Stubs for the rest of kiln-core
namespace {
std::mutex g_log_mutex;
std::vector<std::string> g_lines;
std::map<uintptr_t, std::vector<uint8_t>> g_file;  // "the exe file's" first bytes of functions a foreign hooker patched
// test_code_wait_during_stop: a one-shot pause inside a first install, at its read of the file's bytes (target_for does
// that after the install took code_state's lock and before it stops the other threads).
std::atomic<uintptr_t> g_pause_at{0};      // the target whose file read is watched
std::atomic<DWORD> g_pause_installer{0};   // the installing thread: it runs g_pause_fn once, at that read
std::atomic<DWORD> g_pause_reader{0};      // a code_state caller: its read of the file's bytes is noted
std::atomic<bool> g_pause_reader_read{false};
std::function<void()> g_pause_fn;
// A thread watched at kiln.hooks' code lock: services/hooks_code.h calls test_lock_probe() before lock() takes the
// mutex (KILN_HOOKS_TEST_LOCK_PROBE, this test's build only). A test that holds the lock then knows the caller is at it.
std::atomic<DWORD> g_lock_watch{0};
std::atomic<bool> g_lock_reached{false};
// Texts written to state/hooks.json: the map timer may write the file at any time after boot, also while the process
// exits, so the list and its lock are never destroyed.
std::mutex& g_map_writes_mutex = *new std::mutex;
std::vector<std::string>& g_map_writes = *new std::vector<std::string>;
// The bound of a wait that must end. Generous: the shared build machine can be loaded far beyond its cores, and a
// passing wait returns as soon as its condition holds. test-hooks-v2.sh's own limit per run ends a run sooner.
constexpr std::chrono::seconds kMustEnd{300};
constexpr DWORD kMustEndMs = 300000;
template <class F>
bool until(F done) {
    const auto give_up = std::chrono::steady_clock::now() + kMustEnd;
    while (!done()) {
        if (std::chrono::steady_clock::now() > give_up) return false;
        Sleep(0);
    }
    return true;
}
void file_read_noted() {
    const DWORD me = GetCurrentThreadId();
    if (me == g_pause_reader.load()) g_pause_reader_read = true;  // its next step is the lock
    else if (DWORD installer = me; g_pause_installer.compare_exchange_strong(installer, 0) && g_pause_fn) g_pause_fn();
}
std::vector<kiln::sigdb::LiveDiff> g_live_diffs;
std::filesystem::path g_state_dir;
kiln::svc::Service* g_service = nullptr;
std::map<KilnOwner, std::string> g_owner_names = {{0, "kiln"},
                                                  {1, "service:kiln-chat.dll"},
                                                  {2, "plugin:kiln-emf.dll"},
                                                  {3, "emf:coolmod"},
                                                  {4, "native:alpha"},
                                                  {5, "native:beta"},
                                                  {6, "test"},
                                                  {7, "shroudtopia:modx"},
                                                  {8, "emf:mody"},
                                                  {9, "service:kiln-world.dll"},
                                                  {10, "service:kiln-abilities.dll"},
                                                  {11, "service:kiln-engine.dll"}};
// test_protected_ranges: the core's owner-retiring observers (kiln.internal.hooks subscribes one) and retired owners.
std::vector<std::pair<void(KILN_CALL*)(KilnOwner, void*), void*>> g_retiring;
std::set<KilnOwner> g_retired;
}  // namespace

namespace kiln {
ImageInfo g_image;
const ImageInfo& image() { return g_image; }
const Paths& paths() {
    static Paths p;
    p.state = g_state_dir;
    if (p.game.empty()) {  // as init_paths: the test exe's folder plays the game folder
        wchar_t exe[MAX_PATH];
        const DWORD n = GetModuleFileNameW(nullptr, exe, MAX_PATH);
        p.game = std::filesystem::path(std::wstring(exe, n)).parent_path();
    }
    return p;
}
std::string to_utf8(std::wstring_view w) {
    if (w.empty()) return {};
    std::string s(static_cast<size_t>(WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), nullptr, 0,
                                                          nullptr, nullptr)),
                  0);
    WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), s.data(), static_cast<int>(s.size()), nullptr,
                        nullptr);
    return s;
}
std::wstring to_wide(std::string_view s) {
    if (s.empty()) return {};
    std::wstring w(static_cast<size_t>(MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), nullptr, 0)),
                   0);
    MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), w.data(), static_cast<int>(w.size()));
    return w;
}
double now_ms() {
    LARGE_INTEGER f, c;
    QueryPerformanceFrequency(&f);
    QueryPerformanceCounter(&c);
    return 1000.0 * static_cast<double>(c.QuadPart) / static_cast<double>(f.QuadPart);
}
std::string utc_now() { return "2026-01-01T00:00:00Z"; }
bool write_file_atomic(const std::filesystem::path& file, std::string_view text) {
    std::error_code ec;
    std::filesystem::create_directories(file.parent_path(), ec);
    std::ofstream out(file, std::ios::binary | std::ios::trunc);
    out << text;
    if (file.filename() == L"hooks.json") {
        std::lock_guard lock(g_map_writes_mutex);
        g_map_writes.emplace_back(text);
    }
    return static_cast<bool>(out);
}
namespace log {
void writef(int level, const char*, const char* fmt, ...) {
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    std::lock_guard lock(g_log_mutex);
    g_lines.push_back(std::string(level == KILN_LOG_ERROR ? "E " : level == KILN_LOG_WARN ? "W " : "I ") + buf);
}
}  // namespace log
namespace reg {
std::string owner_name(KilnOwner o) {
    auto it = g_owner_names.find(o);
    return it == g_owner_names.end() ? "(revoked)" : it->second;
}
KilnResult add_owner_retiring(KilnOwner, OwnerRetiringFn fn, void* user, KilnHandle*) {
    g_retiring.push_back({fn, user});
    return KILN_OK;
}
bool owner_alive(KilnOwner o) { return !g_retired.count(o); }
KilnResult remove_owner_retiring(KilnHandle) { return KILN_ERR_NOT_FOUND; }
}  // namespace reg
namespace tick {
bool typed_install_pre() { return false; }
KilnResult session(KilnSessionInfo* out) { *out = {}; out->size = sizeof *out; return KILN_OK; }
KilnResult subscribe_world(KilnOwner, KilnWorldEventFn, void*, KilnHandle*) { return KILN_ERR_UNAVAILABLE; }
}  // namespace tick
namespace sigdb {
bool any_symbol(std::string_view, uintptr_t*) { return false; }
bool any_constant(std::string_view, int64_t*) { return false; }
std::vector<uintptr_t> scan_code(const Pattern&, size_t) { return {}; }
bool hole_value_at(const Pattern&, uintptr_t, std::string_view, int64_t*) { return false; }
bool load_fragment(std::string_view, const std::filesystem::path&, const std::filesystem::path&, FragmentSummary*,
                   std::string*, KilnOwner) {
    return false;
}
bool unload_fragment(std::string_view) { return false; }
}  // namespace sigdb
namespace caps {  // a fragment's capability rows (caps.cpp): no registry here
void fragment_rows(std::string_view) {}
void fragment_gone(std::string_view) {}
}  // namespace caps
namespace sigdb {
bool file_bytes(uintptr_t a, uint8_t* out, size_t n) {
    bool found = false;
    for (auto& [at, bytes] : g_file)
        if (a >= at && a + n <= at + bytes.size()) {
            std::memcpy(out, bytes.data() + (a - at), n);
            found = true;
            break;
        }
    // "the file" equals the live code unless a hooker patched it
    if (!found) std::memcpy(out, reinterpret_cast<const void*>(a), n);
    if (a == g_pause_at.load()) file_read_noted();
    return true;
}
std::string code_difference_note(uintptr_t address, const uint8_t*, const uint8_t*, size_t, size_t off) {
    return "diagnostic at " + std::to_string(address + off);
}
std::atomic<int> g_sym_calls{0};
std::string symbol_name_at(uintptr_t) {
    ++g_sym_calls;
    return {};
}
std::vector<LiveDiff> live_differs() { return g_live_diffs; }
uint64_t sig_revision() { return 1; }
bool sig(std::string_view, SigInfo*) { return false; }
bool sig_status(std::string_view, uintptr_t*, SigStatus*, std::string*) { return false; }
bool sig_at(uintptr_t, SigInfo*) { return false; }
bool fingerprint(uintptr_t, hooks::fp::Fingerprint*) { return false; }
}  // namespace sigdb
namespace svc {
Registrar::Registrar(Service* s) { g_service = s; }
}  // namespace svc
namespace hooks::code {
void test_lock_probe() {
    if (GetCurrentThreadId() == g_lock_watch.load()) g_lock_reached = true;
}
}  // namespace hooks::code
}  // namespace kiln

// ---------------------------------------------------------------------------------------------------------------------
namespace {

int g_fail = 0, g_pass = 0;
void check(bool ok, const char* what, const std::string& detail = "") {
    std::printf("%s %s%s%s\n", ok ? "PASS" : "FAIL", what, detail.empty() ? "" : ": ", detail.c_str());
    std::fflush(stdout);
    ok ? ++g_pass : ++g_fail;
}

bool log_has(const std::string& needle) {
    std::lock_guard lock(g_log_mutex);
    for (const auto& l : g_lines)
        if (l.find(needle) != std::string::npos) return true;
    return false;
}
std::string log_line(const std::string& needle) {
    std::lock_guard lock(g_log_mutex);
    for (const auto& l : g_lines)
        if (l.find(needle) != std::string::npos) return l;
    return "(no line)";
}
size_t log_count(const std::string& needle) {
    std::lock_guard lock(g_log_mutex);
    size_t n = 0;
    for (const auto& l : g_lines)
        if (l.find(needle) != std::string::npos) ++n;
    return n;
}

const KilnHooksApi* A = nullptr;
std::string g_order;  // what ran, in order (single-threaded tests)
std::mutex g_order_mutex;
void ran(char c) {
    std::lock_guard lock(g_order_mutex);
    g_order += c;
}
std::string take_order() {
    std::lock_guard lock(g_order_mutex);
    std::string s;
    s.swap(g_order);
    return s;
}

std::atomic<uint64_t> g_real{0};  // real-function executions
std::atomic<bool> g_probe{false};
std::atomic<uintptr_t> g_probe_ret{0};

KilnHookOrder ord(int prio, const char* label, const char* before = nullptr, const char* after = nullptr) {
    KilnHookOrder o{};
    o.size = sizeof o;
    o.priority = prio;
    o.label = KilnStr{label, std::strlen(label)};
    if (before) o.before = KilnStr{before, std::strlen(before)};
    if (after) o.after = KilnStr{after, std::strlen(after)};
    return o;
}

}  // namespace

// ---------------------------------------------------------------------------------------------------------------------
// The game: functions in the .game section (the image range the stub image() reports).
#pragma code_seg(".game")
extern "C" {
__declspec(noinline) uint64_t game_sum9(uint64_t a, uint64_t b, uint64_t c, uint64_t d, uint64_t e, uint64_t f,
                                        uint64_t g, uint64_t h, uint64_t i) {
    g_real.fetch_add(1);
    if (g_probe.load()) g_probe_ret.store(reinterpret_cast<uintptr_t>(_ReturnAddress()));
    return a + 2 * b + 3 * c + 4 * d + 5 * e + 6 * f + 7 * g + 8 * h + 9 * i;
}
__declspec(noinline) double game_fmix(double a, float b, int c, double d, float e) {
    g_real.fetch_add(1);
    return a * 1000.0 + static_cast<double>(b) * 100.0 + c * 10.0 + d + static_cast<double>(e) / 100.0;
}
__declspec(noinline) uint64_t game_v1(uint64_t a, uint64_t b, uint64_t c, uint64_t d, uint64_t e, uint64_t f) {
    g_real.fetch_add(1);
    return a + 10 * b + 100 * c + 1000 * d + 10000 * e + 100000 * f;
}
#define GAME_ORD(n)                                                                                                    \
    __declspec(noinline) uint64_t game_ord##n(uint64_t x) {                                                            \
        g_real.fetch_add(1);                                                                                           \
        return x * 3 + n;                                                                                              \
    }
GAME_ORD(1)
GAME_ORD(2)
GAME_ORD(3)
GAME_ORD(4)
GAME_ORD(5)
GAME_ORD(6)
GAME_ORD(7)
GAME_ORD(8)
__declspec(noinline) uint64_t game_hdr(uint64_t a, int b) {
    g_real.fetch_add(1);
    return a * 10 + static_cast<uint64_t>(b);
}
#define GAME_LATE(n)                                                                                                   \
    __declspec(noinline) uint64_t game_late##n(uint64_t x) {                                                           \
        g_real.fetch_add(1);                                                                                           \
        return x * 3 + n;                                                                                              \
    }
GAME_LATE(1)
GAME_LATE(2)
GAME_LATE(3)
GAME_LATE(4)
__declspec(noinline) uint64_t game_rr(uint64_t x) {
    g_real.fetch_add(1);
    return x * 3 + 5;
}
__declspec(noinline) uint64_t game_rv(uint64_t x) {
    g_real.fetch_add(1);
    return x * 3 + 6;
}
__declspec(noinline) uint64_t game_chaos(uint64_t x) {
    g_real.fetch_add(1);
    return x * 3 + 7;
}
__declspec(noinline) uint64_t game_stress(uint64_t x) {
    g_real.fetch_add(1);
    return x * 3 + 1;
}
__declspec(noinline) uint64_t game_nested(uint64_t x) {  // calls another hooked target
    g_real.fetch_add(1);
    return game_stress(x) + 1;
}
__declspec(noinline) int game_throw(int x) {
    g_real.fetch_add(1);
    if (x) throw 42;
    return x + 7;
}
__declspec(noinline) int game_av(int x) {
    g_real.fetch_add(1);
    if (x) *static_cast<volatile int*>(nullptr) = x;
    return x + 7;
}
__declspec(noinline) uint64_t game_fault(uint64_t x) {
    g_real.fetch_add(1);
    return x + 1;
}
__declspec(noinline) uint64_t game_entry(uint64_t x) {  // test_entry_check: the host refuses entry links here
    g_real.fetch_add(1);
    return x * 5 + 1;
}
__declspec(noinline) uint64_t game_entry_ok(uint64_t x) {  // test_entry_check: the host allows them here
    g_real.fetch_add(1);
    return x * 5 + 2;
}
__declspec(noinline) uint64_t game_site(uint64_t x) {  // test_site_check: the host refuses mid links here
    g_real.fetch_add(1);
    return x * 7 + 1;
}
__declspec(noinline) uint64_t game_site_ok(uint64_t x) {  // test_site_check: the host allows them here
    g_real.fetch_add(1);
    return x * 7 + 2;
}
__declspec(noinline) uint64_t game_revoked(uint64_t x) {  // test_revoked_owner: a revoked owner installs nothing here
    g_real.fetch_add(1);
    return x * 11 + 3;
}
}
#pragma code_seg()

// Hand-assembled game functions with known instruction boundaries (1, 5, 7, 10, 14), `int f(int x)` = x + 1:
//   push rbx; sub rsp,20h; mov eax,ecx; add eax,1; add rsp,20h; pop rbx; ret
#define GAME_ASM(name)                                                                                                 \
    ".globl " #name "\n.def " #name "; .scl 2; .type 32; .endef\n" #name ":\n"                                         \
    "  push rbx\n  sub rsp, 0x20\n  mov eax, ecx\n  add eax, 1\n  add rsp, 0x20\n  pop rbx\n  ret\n"                    \
    "  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n"    \
    "  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n"
extern "C" {
int game_asm_flags(int);
extern char game_asm_flags_hook[];
int game_asm_regs(int);
extern char game_asm_regs_hook[];
int game_asm_fb(int);
int game_asm_code(int);
int game_asm_code_hold(int);
int game_asm_code_stop(int);
extern char game_code_many[];
int game_asm_fo(int);
int game_asm_cs(int);
extern char game_asm_cs_call[];
extern char game_asm_cs_next[];
int game_asm_cs_callee(int);
// test_wrapped_calls: game_asm_wcN(x) = game_asm_wcN_callee(x) + 100 = x + 101 (GAME_CALL)
#define GAME_CALL_DECL(n) int game_asm_wc##n(int); extern char game_asm_wc##n##_call[]; int game_asm_wc##n##_callee(int);
GAME_CALL_DECL(1)
GAME_CALL_DECL(2)
GAME_CALL_DECL(3)
GAME_CALL_DECL(4)
GAME_CALL_DECL(5)
// game_asm_wc7 holds a value in r13 across its call; game_asm_wc7_wrap stores r13 and goes on without touching it.
int game_asm_wc7(int);
extern char game_asm_wc7_call[];
int game_asm_wc7_callee(int);
int game_asm_wc7_wrap(int);
uint64_t g_wc_seen_reg;
int (*g_wc_reg_next)(int);
// game_asm_wc6 calls game_asm_wc6_jump, a jump the linker could have left (E9) to game_asm_wc6_callee.
int game_asm_wc6(int);
extern char game_asm_wc6_call[];
extern char game_asm_wc6_jump[];
int game_asm_wc6_callee(int);
int game_asm_game_before(int);
int game_asm_game_over(int);
int game_asm_game_dest(int);
int game_asm_mid(int);
int game_asm_mid2(int);
int game_asm_mid3(int);
int game_asm_two(int);
int game_asm_two_owners(int);
int game_asm_mix(int);
int game_asm_park(int);
int game_asm_idle(int);
int game_asm_idle2(int);
extern char game_many[];
extern char game_start_many[];
int game_asm_park_jcc(int);
void game_asm_park_done(void);
int game_asm_er1(int);
int game_asm_er2(int);
int game_asm_er3(int);
int game_asm_alt(int);
extern unsigned char game_asm_bad[];
int kiln_check_call(void* fn, int x);
void* g_exit_thread = nullptr;  // kernel32!ExitThread, for game_asm_park_done
}
// Mid hooks at a function entry that return early, redirect or do nothing (test_mid_entry_semantics):
//   game_asm_er*: x + 1 (GAME_ASM). game_asm_alt: x + 1000. game_asm_bad: bytes no decoder takes (push es is invalid in
//   64-bit mode), so the first detour on it is refused; the test rewrites them into GAME_ASM's code later.
// kiln_check_call(fn, x): calls fn(x) and returns 0xBADBAD when rsp after the call is not what it was before (a mid
// stub that resumed with a wrong rsp).
__asm__(".intel_syntax noprefix\n.section .game,\"xr\"\n" GAME_ASM(game_asm_er1) GAME_ASM(game_asm_er2) GAME_ASM(game_asm_er3)
        ".globl game_asm_alt\n.def game_asm_alt; .scl 2; .type 32; .endef\ngame_asm_alt:\n"
        "  lea eax, [rcx + 1000]\n  ret\n"
        "  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n"
        ".globl game_asm_bad\ngame_asm_bad:\n"
        "  .byte 0x06, 0x06, 0x06, 0x06, 0x06, 0x06, 0x06, 0x06, 0x06, 0x06, 0x06, 0x06, 0x06, 0x06, 0x06, 0x06\n"
        "  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n"
        ".text\n"
        ".globl kiln_check_call\n.def kiln_check_call; .scl 2; .type 32; .endef\n.seh_proc kiln_check_call\nkiln_check_call:\n"
        "  push rbx\n  .seh_pushreg rbx\n  sub rsp, 0x20\n  .seh_stackalloc 0x20\n  .seh_endprologue\n"
        "  mov rbx, rsp\n  mov rax, rcx\n  mov ecx, edx\n  call rax\n  cmp rsp, rbx\n  je 1f\n"
        "  mov rsp, rbx\n  mov eax, 0xBADBAD\n"
        "1:\n  add rsp, 0x20\n  pop rbx\n  ret\n.seh_endproc\n");
__asm__(".intel_syntax noprefix\n.section .game,\"xr\"\n" GAME_ASM(game_asm_fb) GAME_ASM(game_asm_fo)
            GAME_ASM(game_asm_mid) GAME_ASM(game_asm_mid2) GAME_ASM(game_asm_mid3) GAME_ASM(game_asm_mix)
                GAME_ASM(game_asm_two) GAME_ASM(game_asm_two_owners)
                GAME_ASM(game_asm_code) GAME_ASM(game_asm_code_hold) GAME_ASM(game_asm_code_stop)
                GAME_ASM(game_asm_game_before) GAME_ASM(game_asm_game_over) GAME_ASM(game_asm_game_dest) ".text\n");

// A game call site with Kiln's paired call-site hooks (test_callsite_neighbour; XHL Planting Assistant's sites, as at the
// client's rva 0x28bf28): game_asm_cs_call is `call game_asm_cs_callee` (E8 rel32), game_asm_cs_next the 5-byte
// `mov edx, 1` after it. game_asm_cs(x) = game_asm_cs_callee(x) + 1 = x + 2.
__asm__(".intel_syntax noprefix\n.section .game,\"xr\"\n.balign 32, 0xCC\n"
        ".globl game_asm_cs\n.def game_asm_cs; .scl 2; .type 32; .endef\ngame_asm_cs:\n"
        "  sub rsp, 0x28\n"
        ".globl game_asm_cs_call\ngame_asm_cs_call:\n"
        "  call game_asm_cs_callee\n"
        ".globl game_asm_cs_next\ngame_asm_cs_next:\n"
        "  mov edx, 1\n  add eax, edx\n  add rsp, 0x28\n  ret\n"
        "  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n"
        "  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n"
        GAME_ASM(game_asm_cs_callee) ".text\n");

// One game call with code around it, and its callee (x + 1), for test_wrapped_calls.
#define GAME_CALL(name)                                                                                                \
    ".balign 32, 0xCC\n"                                                                                               \
    ".globl " #name "\n.def " #name "; .scl 2; .type 32; .endef\n" #name ":\n"                                         \
    "  sub rsp, 0x28\n"                                                                                                \
    ".globl " #name "_call\n" #name "_call:\n"                                                                         \
    "  call " #name "_callee\n  add eax, 100\n  add rsp, 0x28\n  ret\n"                                                \
    ".balign 32, 0xCC\n"
__asm__(".intel_syntax noprefix\n.section .game,\"xr\"\n"
        GAME_CALL(game_asm_wc1) GAME_ASM(game_asm_wc1_callee) GAME_CALL(game_asm_wc2) GAME_ASM(game_asm_wc2_callee)
        GAME_CALL(game_asm_wc3) GAME_ASM(game_asm_wc3_callee) GAME_CALL(game_asm_wc4) GAME_ASM(game_asm_wc4_callee)
        GAME_CALL(game_asm_wc5) GAME_ASM(game_asm_wc5_callee) ".text\n");

__asm__(".intel_syntax noprefix\n.section .game,\"xr\"\n.balign 32, 0xCC\n"
        ".globl game_asm_wc6\n.def game_asm_wc6; .scl 2; .type 32; .endef\ngame_asm_wc6:\n"
        "  sub rsp, 0x28\n"
        ".globl game_asm_wc6_call\ngame_asm_wc6_call:\n"
        "  call game_asm_wc6_jump\n  add eax, 100\n  add rsp, 0x28\n  ret\n"
        ".balign 32, 0xCC\n"
        ".globl game_asm_wc6_jump\ngame_asm_wc6_jump:\n"
        "  .byte 0xE9\n  .long game_asm_wc6_callee - game_asm_wc6_jump - 5\n"
        ".balign 32, 0xCC\n"
        GAME_ASM(game_asm_wc6_callee) ".text\n");

__asm__(".intel_syntax noprefix\n.section .game,\"xr\"\n.balign 32, 0xCC\n"
        ".globl game_asm_wc7\n.def game_asm_wc7; .scl 2; .type 32; .endef\ngame_asm_wc7:\n"
        "  push r13\n  sub rsp, 0x20\n  mov r13d, 0x5eed\n"
        ".globl game_asm_wc7_call\ngame_asm_wc7_call:\n"
        "  call game_asm_wc7_callee\n  add eax, 100\n  add rsp, 0x20\n  pop r13\n  ret\n"
        ".balign 32, 0xCC\n"
        GAME_ASM(game_asm_wc7_callee)
        ".text\n.globl game_asm_wc7_wrap\ngame_asm_wc7_wrap:\n"
        "  mov qword ptr [rip + g_wc_seen_reg], r13\n  jmp qword ptr [rip + g_wc_reg_next]\n");

// 16 more of them for test_code_lock_order: first installs while other threads poll code_state.
__asm__(".intel_syntax noprefix\n.section .game,\"xr\"\n.balign 32, 0xCC\n"
        ".globl game_code_many\n.def game_code_many; .scl 2; .type 32; .endef\ngame_code_many:\n"
        ".rept 16\n  push rbx\n  sub rsp, 0x20\n  mov eax, ecx\n  add eax, 1\n  add rsp, 0x20\n  pop rbx\n  ret\n  .balign 32, 0xCC\n.endr\n"
        ".text\n");

// 48 more for test_installs_while_threads_start: first installs while other threads keep creating threads.
__asm__(".intel_syntax noprefix\n.section .game,\"xr\"\n.balign 32, 0xCC\n"
        ".globl game_start_many\n.def game_start_many; .scl 2; .type 32; .endef\ngame_start_many:\n"
        ".rept 48\n  push rbx\n  sub rsp, 0x20\n  mov eax, ecx\n  add eax, 1\n  add rsp, 0x20\n  pop rbx\n  ret\n  .balign 32, 0xCC\n.endr\n"
        ".text\n");

// Filler that makes the test's code section longer than KILN_HOOKS_CODE_RANGE_MAX (test_code_range_limit); never run.
__asm__(".section .game,\"xr\"\n.balign 4096, 0xCC\ngame_code_filler:\n.fill 0x10400, 1, 0xCC\n.text\n");

// 600 small functions, 32 bytes apart, `int f(int x)` = x + 1, for the target-cap test (512 distinct addresses to hook).
__asm__(".intel_syntax noprefix\n.section .game,\"xr\"\n.balign 32, 0xCC\n"
        ".globl game_many\n.def game_many; .scl 2; .type 32; .endef\ngame_many:\n"
        ".rept 600\n  push rbx\n  sub rsp, 0x20\n  mov eax, ecx\n  add eax, 1\n  add rsp, 0x20\n  pop rbx\n  ret\n  .balign 32, 0xCC\n.endr\n"
        ".text\n");

// Functions that jump into their own hook place (test_no_memory_near). Each place is `lea eax, [rcx + 1]` (3 bytes),
// `add eax, 2` (3), `mov edx, 5` (5), `add eax, 16` (3): the short detour replaces 6 bytes, the long one 14.
//   game_far_hit:   x == 0 goes to the last of them (+11) from the function's chained part: f(0) = 116, f(x) = x + 19
//                   (its unwind data by hand: not every clang has .seh_startchained)
//   game_far_clean: nothing jumps there: f(x) = x + 19
//   game_near_hit:  x == 0 goes to the second one (+3): f(0) = 118, f(x) = x + 19
#define GAME_PLACE(name, at_3, at_11, first, part)                                                                     \
    ".balign 32, 0xCC\n.globl " #name "\n.def " #name "; .scl 2; .type 32; .endef\n.seh_proc " #name "\n" #name ":\n"  \
    "  sub rsp, 0x28\n  .seh_stackalloc 0x28\n  .seh_endprologue\n  mov eax, 100\n  test ecx, ecx\n" first             \
    ".globl " #name "_at\n" #name "_at:\n"                                                                             \
    "  lea eax, [rcx + 1]\n" at_3 "  add eax, 2\n  mov edx, 5\n" at_11 "  add eax, 16\n"                               \
    "  add rsp, 0x28\n  ret\n.seh_endproc\n" part
extern "C" {
int game_far_hit(int);
extern char game_far_hit_at[];
int game_far_clean(int);
extern char game_far_clean_at[];
int game_near_hit(int);
extern char game_near_hit_at[];
int game_near_hit2(int);
extern char game_near_hit2_at[];
}
__asm__(".intel_syntax noprefix\n.section .game,\"xr\"\n"
        GAME_PLACE(game_far_hit, "", "71:\n", "  je 72f\n",
                   "game_far_hit_part:\n72:\n  nop\n  jmp 71b\ngame_far_hit_part_end:\n"
                   ".section .xdata,\"dr\"\n.balign 4\n"
                   "game_far_hit_unwind:\n.byte 1, 4, 1, 0, 4, 0x42, 0, 0\n"  // sub rsp, 0x28, as .seh_stackalloc writes it
                   "game_far_hit_chain:\n.byte 0x21, 0, 0, 0\n"               // UNW_FLAG_CHAININFO: the function follows
                   ".long game_far_hit@IMGREL, game_far_hit_part@IMGREL, game_far_hit_unwind@IMGREL\n"
                   ".section .pdata,\"dr\"\n.balign 4\n"
                   ".long game_far_hit_part@IMGREL, game_far_hit_part_end@IMGREL, game_far_hit_chain@IMGREL\n"
                   ".section .game,\"xr\"\n")
        GAME_PLACE(game_far_clean, "", "", "", "")
        GAME_PLACE(game_near_hit, "73:\n", "", "  je 73f\n", "")
        GAME_PLACE(game_near_hit2, "74:\n", "", "  je 74f\n", "") ".text\n");

// Functions for threads that are paused inside the bytes a first detour replaces (test_parked_threads).
//   game_asm_park:     push rbx (1 byte) | sub rsp,20h (4 bytes) ...      int f(int x) = x + 1
//   game_asm_park_jcc: test ecx,ecx (2) | jne short (2; safetyhook relocates it to a 6-byte jcc) | mov eax,100 (5)
//                      f(0) = 100, f(x) = x + 1. A thread paused after the jne is at offset 4 here and at offset 8 in the
//                      trampoline.
// game_asm_park_done is where a parked thread's crafted stack returns to: ExitThread(eax).
__asm__(".intel_syntax noprefix\n.section .game,\"xr\"\n" GAME_ASM(game_asm_park) GAME_ASM(game_asm_idle) GAME_ASM(game_asm_idle2)
        ".globl game_asm_park_jcc\n.def game_asm_park_jcc; .scl 2; .type 32; .endef\ngame_asm_park_jcc:\n"
        "  test ecx, ecx\n  jne 1f\n  mov eax, 100\n  ret\n1:\n  lea eax, [rcx + 1]\n  ret\n"
        "  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n"
        ".globl game_asm_park_done\n.def game_asm_park_done; .scl 2; .type 32; .endef\ngame_asm_park_done:\n"
        "  mov ecx, eax\n  sub rsp, 8\n  jmp qword ptr [rip + g_exit_thread]\n"
        "  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n"
        ".text\n");

// flags: `cmp ecx,5` then (hook point) `mov eax,0` (does not touch the flags), then `setz al`: 1 when x == 5. A hook at the
// hook point sees live flags.
__asm__(".intel_syntax noprefix\n.section .game,\"xr\"\n"
        ".globl game_asm_flags\n.def game_asm_flags; .scl 2; .type 32; .endef\ngame_asm_flags:\n"
        "  cmp ecx, 5\n"
        ".globl game_asm_flags_hook\ngame_asm_flags_hook:\n"
        "  mov eax, 0\n  setz al\n  ret\n"
        "  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n  int3\n"
        // regs: load distinct values, hook point (mov eax,1), then check each (r13 is rewritten by the handler)
        ".globl game_asm_regs\n.def game_asm_regs; .scl 2; .type 32; .endef\ngame_asm_regs:\n"
        "  push rbx\n  push rsi\n  push rdi\n  push r12\n  push r13\n  push r14\n  push r15\n  sub rsp, 0x20\n"
        "  mov rbx, 0x1111\n  mov rsi, 0x2222\n  mov rdi, 0x3333\n  mov r12, 0x4444\n  mov r13, 0x5555\n"
        "  mov r14, 0x6666\n  mov r15, 0x7777\n  mov r10, 0x8888\n  mov r11, 0x9999\n  mov r8, 0xaaaa\n  mov r9, 0xbbbb\n"
        "  mov rdx, 0xcccc\n"
        ".globl game_asm_regs_hook\ngame_asm_regs_hook:\n"
        "  mov eax, 1\n"
        "  cmp rbx, 0x1111\n  jne 1f\n  cmp rsi, 0x2222\n  jne 1f\n  cmp rdi, 0x3333\n  jne 1f\n"
        "  cmp r12, 0x4444\n  jne 1f\n  cmp r13, 0x5556\n  jne 1f\n  cmp r14, 0x6666\n  jne 1f\n"
        "  cmp r15, 0x7777\n  jne 1f\n  cmp r10, 0x8888\n  jne 1f\n  cmp r11, 0x9999\n  jne 1f\n"
        "  cmp r8, 0xaaaa\n  jne 1f\n  cmp r9, 0xbbbb\n  jne 1f\n  cmp rdx, 0xcccc\n  jne 1f\n"
        "  jmp 2f\n"
        "1:\n  xor eax, eax\n"
        "2:\n  add rsp, 0x20\n  pop r15\n  pop r14\n  pop r13\n  pop r12\n  pop rdi\n  pop rsi\n  pop rbx\n  ret\n"
        "  int3\n  int3\n  int3\n  int3\n"
        ".text\n");

namespace {

// ---------------------------------------------------------------------------------------------------------------------
// Handlers
using Fn9 = uint64_t (*)(uint64_t, uint64_t, uint64_t, uint64_t, uint64_t, uint64_t, uint64_t, uint64_t, uint64_t);

template <int N>
struct L9 {  // raw link on a 9-argument function; link 2 also bumps arg 0 and (stack) arg 8
    static inline Fn9 orig = nullptr;
    static inline KilnHandle h = 0;
    static inline uintptr_t seen = 0;
    static inline uintptr_t align = 0;
    static uint64_t fn(uint64_t a, uint64_t b, uint64_t c, uint64_t d, uint64_t e, uint64_t f, uint64_t g, uint64_t hh,
                       uint64_t i) {
        seen = A->caller(h);  // before anything else is called
        align = reinterpret_cast<uintptr_t>(_AddressOfReturnAddress()) & 15;
        ran(static_cast<char>('0' + N));
        if (N == 2) a += 1, i += 100;
        return orig(a, b, c, d, e, f, g, hh, i);
    }
};

uint64_t expect9(uint64_t a, uint64_t b, uint64_t c, uint64_t d, uint64_t e, uint64_t f, uint64_t g, uint64_t h,
                 uint64_t i) {
    return a + 2 * b + 3 * c + 4 * d + 5 * e + 6 * f + 7 * g + 8 * h + 9 * i;
}

using FnF = double (*)(double, float, int, double, float);
template <int N>
struct LF {
    static inline FnF orig = nullptr;
    static inline KilnHandle h = 0;
    static double fn(double a, float b, int c, double d, float e) {
        ran(static_cast<char>('0' + N));
        if (N == 1) a += 1.0;
        if (N == 2) e *= 2.0f, d += 0.25;
        const double r = orig(a, b, c, d, e);
        return N == 3 ? r + 0.5 : r;
    }
};
double expectF(double a, float b, int c, double d, float e) {
    return a * 1000.0 + static_cast<double>(b) * 100.0 + c * 10.0 + d + static_cast<double>(e) / 100.0;
}

// Structured (detour2) on the 9-argument function.
std::atomic<uintptr_t> g_s2_caller{0};
uintptr_t KILN_CALL s2_fn(KilnHookCall2* c, void* user) {
    g_s2_caller = c->caller;
    ran(static_cast<char>(reinterpret_cast<uintptr_t>(user)));
    c->args[8] += 1000;  // a stack argument
    c->args[2] += 1;
    return A->call_original2(c) + 1;
}

// Ordering links: each records its letter and forwards.
template <int N>
struct LO {
    static inline uint64_t (*orig)(uint64_t) = nullptr;
    static uint64_t fn(uint64_t x) {
        ran(static_cast<char>('a' + N));
        return orig(x);
    }
};
template <int N>
KilnHandle add_ord(uintptr_t target, KilnOwner owner, int prio, const char* before = nullptr, const char* after = nullptr) {
    KilnHandle h = 0;
    const std::string label = std::string("ord") + static_cast<char>('a' + N);
    const KilnHookOrder o = ord(prio, label.c_str(), before, after);
    // the label pointer only has to live for the call
    const KilnResult r = A->raw_detour(owner, target, &o, reinterpret_cast<void*>(&LO<N>::fn),
                                       reinterpret_cast<void**>(&LO<N>::orig), &h);
    return r == KILN_OK ? h : 0;
}

// An ordering link with order flags; `size` lets a test pass the KilnHookOrder of a plugin built before `flags` existed.
template <int N>
KilnHandle add_ord_flags(uintptr_t target, KilnOwner owner, int prio, uint32_t flags, uint32_t size = sizeof(KilnHookOrder)) {
    KilnHandle h = 0;
    const std::string label = std::string("ord") + static_cast<char>('a' + N);
    KilnHookOrder o = ord(prio, label.c_str());
    o.flags = flags;
    o.size = size;
    const KilnResult r = A->raw_detour(owner, target, &o, reinterpret_cast<void*>(&LO<N>::fn),
                                       reinterpret_cast<void**>(&LO<N>::orig), &h);
    return r == KILN_OK ? h : 0;
}

// ---------------------------------------------------------------------------------------------------------------------
// Stand-in "other engine": Enshwick-style E9 hook (hookchain spike). The relay is allocated near the function.
uint8_t* near_alloc(const void* where, size_t n) {
    const uintptr_t base = reinterpret_cast<uintptr_t>(where) & ~uintptr_t{0xFFFF};
    for (uintptr_t d = 0x10000; d < 0x70000000; d += 0x10000)
        for (int dir = 0; dir < 2; ++dir) {
            const uintptr_t a = dir ? base + d : base - d;
            void* p = VirtualAlloc(reinterpret_cast<void*>(a), n, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
            if (p) return static_cast<uint8_t*>(p);
        }
    return nullptr;
}
void abs_jmp(uint8_t* at, const void* to) {  // FF 25 00000000 <abs64>
    at[0] = 0xFF, at[1] = 0x25;
    std::memset(at + 2, 0, 4);
    const uint64_t a = reinterpret_cast<uint64_t>(to);
    std::memcpy(at + 6, &a, 8);
}
void rel_jmp(uint8_t* at, const void* to) {  // E9 rel32
    at[0] = 0xE9;
    const int32_t rel = static_cast<int32_t>(static_cast<const uint8_t*>(to) - (at + 5));
    std::memcpy(at + 1, &rel, 4);
}

uint8_t* g_fb_tramp = nullptr;
uint8_t* g_fo_tramp = nullptr;
int foreign_detour_fb(int x) {
    ran('F');
    return reinterpret_cast<int (*)(int)>(g_fb_tramp)(x);
}
int foreign_detour_fo(int x) {
    ran('F');
    return reinterpret_cast<int (*)(int)>(g_fo_tramp)(x);
}
uint8_t* g_cs_tramp = nullptr;
int foreign_detour_cs(int x) {
    ran('F');
    return reinterpret_cast<int (*)(int)>(g_cs_tramp)(x);
}

// Hooks `func` the way Enshwick does (5-byte E9 to a nearby relay; its trampoline relocates an E9 already there).
// Returns the relay so the caller can inspect it.
uint8_t* foreign_hook(uint8_t* func, void* detour, uint8_t** tramp_out) {
    uint8_t* arena = near_alloc(func, 0x1000);
    if (!arena) return nullptr;
    uint8_t* relay = arena + 0x100;
    uint8_t* tramp = arena + 0x200;
    abs_jmp(relay, detour);
    std::memcpy(tramp, func, 5);
    if (func[0] == 0xE9) {
        int32_t rel;
        std::memcpy(&rel, func + 1, 4);
        rel_jmp(tramp, func + 5 + rel);
    }
    abs_jmp(tramp + 5, func + 5);
    *tramp_out = tramp;
    DWORD old;
    VirtualProtect(func, 16, PAGE_EXECUTE_READWRITE, &old);
    rel_jmp(func, relay);
    FlushInstructionCache(GetCurrentProcess(), func, 16);
    return relay;
}

void snapshot_file(const void* func) {
    g_file[reinterpret_cast<uintptr_t>(func)] =
        std::vector<uint8_t>(static_cast<const uint8_t*>(func), static_cast<const uint8_t*>(func) + 16);
}

std::string exe_name_lower() {
    wchar_t path[MAX_PATH];
    const DWORD n = GetModuleFileNameW(nullptr, path, MAX_PATH);
    std::string s = kiln::to_utf8(std::wstring_view(path, n));
    s = s.substr(s.find_last_of("\\/") + 1);
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return s;
}
std::string lower(std::string s) {
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return s;
}

// ---------------------------------------------------------------------------------------------------------------------
// call sites (never tail calls: a real return address into each)
std::atomic<uint64_t> g_sink{0};
Fn9 volatile g_p9 = game_sum9;
__declspec(noinline) uint64_t callsite_a(uint64_t a, uint64_t b, uint64_t c, uint64_t d, uint64_t e, uint64_t f,
                                         uint64_t g, uint64_t h, uint64_t i) {
    const uint64_t r = g_p9(a, b, c, d, e, f, g, h, i);
    g_sink.fetch_add(1);
    return r;
}
__declspec(noinline) uint64_t callsite_b(uint64_t a, uint64_t b, uint64_t c, uint64_t d, uint64_t e, uint64_t f,
                                         uint64_t g, uint64_t h, uint64_t i) {
    const uint64_t r = g_p9(a, b, c, d, e, f, g, h, i);
    g_sink.fetch_add(2);
    return r;
}

// SEH wrapper: no C++ objects here.
int call_av(int x, DWORD* code) {
    __try {
        return game_av(x);
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        return -1;
    }
}

// ---------------------------------------------------------------------------------------------------------------------
void test_code_inspection() {
    std::puts("-- original code: read_original and code_state on the real service (detours, patches, write, an unreadable page)");
    const uintptr_t at = reinterpret_cast<uintptr_t>(&game_asm_code);
    snapshot_file(reinterpret_cast<void*>(at));
    uint8_t original[16] = {};
    uint32_t state = 99; uint64_t generation = 0;
    check(A->read_original && A->code_state && A->read_original(at, original, sizeof original) == KILN_OK,
          "the table has read_original and code_state; read_original copies the file's bytes");
    check(A->code_state(at, 16, &state, &generation) == KILN_OK && state == KILN_CODE_ORIGINAL,
          "a function nobody changed is ORIGINAL");
    const auto before = generation;
    static int (*continuation)(int) = nullptr;
    static auto handler = +[](int x) { return continuation(x); };
    KilnHandle h = 0;
    check(A->raw_detour(6, at, nullptr, reinterpret_cast<void*>(handler), reinterpret_cast<void**>(&continuation), &h) == KILN_OK,
          "the registry places a detour on it");
    check(A->code_state(at, 16, &state, &generation) == KILN_OK && state == KILN_CODE_MANAGED && generation > before,
          "its detour is MANAGED and the generation moved");
    uint8_t after[16] = {};
    check(A->read_original(at, after, sizeof after) == KILN_OK && !std::memcmp(original, after, sizeof after),
          "read_original still returns the file's bytes under the detour");
    check(A->code_state(at + 7, 9, &state, &generation) == KILN_OK && state == KILN_CODE_ORIGINAL,
          "the detour owns the instructions it overwrote, not the rest of the function");
    uint64_t again = 0;
    check(A->code_state(at, 16, &state, &generation) == KILN_OK && A->code_state(at, 16, &state, &again) == KILN_OK &&
              again == generation,
          "the same range asked twice with nothing changed keeps the generation");
    const auto installed = generation;
    A->revoke(h);  // the bytes stay: only the chain changes
    check(A->code_state(at, 16, &state, &generation) == KILN_OK && state == KILN_CODE_MANAGED && generation > installed,
          "after the revoke the detour stays MANAGED (an empty chain) and the generation moved");
    const uint8_t patch = original[10] ^ 0x7f;
    KilnHandle p = 0;
    check(A->patch(6, at + 10, &patch, 1, &p) == KILN_OK &&
          A->code_state(at + 10, 1, &state, &generation) == KILN_OK && state == KILN_CODE_MANAGED,
          "a patch's byte is MANAGED");
    const auto patched = generation;
    A->unpatch(p);
    check(A->code_state(at + 10, 1, &state, &generation) == KILN_OK && state == KILN_CODE_ORIGINAL && generation > patched,
          "unpatch makes it ORIGINAL again and moves the generation");
    A->write(at + 10, &patch, 1);  // write owns nothing: like another module's patch
    check(A->code_state(at, 16, &state, &generation) == KILN_OK && state == KILN_CODE_FOREIGN,
          "a byte from write beside Kiln's detour is FOREIGN");
    A->write(at + 10, original + 10, 1);
    DWORD old = 0, ignored = 0;
    check(VirtualProtect(reinterpret_cast<void*>(at), 16, PAGE_NOACCESS, &old) != 0, "the test page is made unreadable");
    const auto result = A->code_state(at, 16, &state, &generation);
    VirtualProtect(reinterpret_cast<void*>(at), 16, old, &ignored);
    check(result == KILN_OK && state == KILN_CODE_UNKNOWN, "an unreadable page is UNKNOWN (guarded read), never the file's bytes");
    std::atomic<bool> done{false}; std::atomic<unsigned> polls{0}, bad{0};
    std::thread observer([&] {
        do { uint32_t s; uint64_t g;
             if (A->code_state(at + 10, 1, &s, &g) != KILN_OK || s > KILN_CODE_MANAGED) ++bad;
             ++polls;
        } while (!done.load());
    });
    for (int i = 0; i < 1000; ++i) {
        KilnHandle handle = 0;
        if (A->patch(6, at + 10, &patch, 1, &handle) != KILN_OK || A->unpatch(handle) != KILN_OK) ++bad;
        if (A->raw_detour(6, at, nullptr, reinterpret_cast<void*>(handler), reinterpret_cast<void**>(&continuation), &handle) != KILN_OK ||
            A->revoke(handle) != KILN_OK) ++bad;
    }
    done = true; observer.join();
    check(polls > 0 && bad == 0, "a poller sees only ORIGINAL or MANAGED while patches and links come and go 1000 times");
}

// write() across two pages of different protections gives each page its own back: VirtualProtect answers the first
// page's alone, and that set back over the whole range turned a data page after code read-only and executable.
void test_write_across_pages() {
    auto* mem = static_cast<uint8_t*>(VirtualAlloc(nullptr, 0x2000, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
    check(mem != nullptr, "two pages for the write across them");
    if (!mem) return;
    DWORD old = 0;
    VirtualProtect(mem, 0x1000, PAGE_EXECUTE_READ, &old);  // code, then data
    const uint8_t bytes[8] = {1, 2, 3, 4, 5, 6, 7, 8};
    check(A->write(reinterpret_cast<uintptr_t>(mem) + 0xFFC, bytes, sizeof bytes) == KILN_OK &&
              !std::memcmp(mem + 0xFFC, bytes, sizeof bytes),
          "a write across a code page and a data page lands");
    MEMORY_BASIC_INFORMATION code{}, data{};
    VirtualQuery(mem, &code, sizeof code);
    VirtualQuery(mem + 0x1000, &data, sizeof data);
    check(code.Protect == PAGE_EXECUTE_READ, "the code page is execute-read again");
    check(data.Protect == PAGE_READWRITE, "the data page is read-write again, not the code page's protection",
          "protect " + std::to_string(data.Protect));
    VirtualFree(mem, 0, MEM_RELEASE);

    // A write crossing from a committed page into a reserved (uncommitted) page refuses without changing a byte.
    auto* res = static_cast<uint8_t*>(VirtualAlloc(nullptr, 0x2000, MEM_RESERVE, PAGE_NOACCESS));
    check(res != nullptr && VirtualAlloc(res, 0x1000, MEM_COMMIT, PAGE_READWRITE) != nullptr,
          "committed page followed by reserved page");
    if (res) {
        std::memset(res + 0xFF8, 0xAA, 8);
        check(A->write(reinterpret_cast<uintptr_t>(res) + 0xFFC, bytes, sizeof bytes) != KILN_OK,
              "write into reserved second page is refused");
        check(res[0xFFC] == 0xAA && res[0xFFF] == 0xAA, "first page stays untouched when second page is reserved");
        VirtualFree(res, 0, MEM_RELEASE);
    }

    // A write crossing from a writable committed page into a committed read-only file mapping fails VirtualProtect
    // on the second region: it must roll back the first region's protection and leave its bytes untouched.
    HANDLE mapping = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, 0x10000, nullptr);
    auto* slot = static_cast<uint8_t*>(VirtualAlloc(nullptr, 0x20000, MEM_RESERVE, PAGE_NOACCESS));
    if (mapping && slot) {
        VirtualFree(slot, 0, MEM_RELEASE);
        auto* rw = static_cast<uint8_t*>(VirtualAlloc(slot, 0x10000, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
        auto* ro = rw ? static_cast<uint8_t*>(MapViewOfFileEx(mapping, FILE_MAP_READ, 0, 0, 0x10000, slot + 0x10000))
                      : nullptr;
        if (rw && ro) {
            std::memset(rw + 0xFFF8, 0xCC, 8);
            VirtualProtect(rw, 0x10000, PAGE_EXECUTE_READ, &old);
            check(A->write(reinterpret_cast<uintptr_t>(rw) + 0xFFFC, bytes, sizeof bytes) != KILN_OK,
                  "write into read-only mapped second region is refused");
            MEMORY_BASIC_INFORMATION first{};
            VirtualQuery(rw, &first, sizeof first);
            check(first.Protect == PAGE_EXECUTE_READ, "first region's protection is restored after second region fails");
            check(rw[0xFFFC] == 0xCC && rw[0xFFFF] == 0xCC,
                  "first region stays untouched when second region's VirtualProtect fails");
        }
        if (ro) UnmapViewOfFile(ro);
        if (rw) VirtualFree(rw, 0, MEM_RELEASE);
    }
    if (mapping) CloseHandle(mapping);
}

void test_write_limits_and_guards() {
    constexpr size_t page = 4096, size = 65 * page;
    auto* mem = static_cast<uint8_t*>(VirtualAlloc(nullptr, size, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
    check(mem != nullptr, "pages for a large legacy write");
    if (!mem) return;
    const auto at = reinterpret_cast<uintptr_t>(mem);
    DWORD old = 0;
    MEMORY_BASIC_INFORMATION info{};
    for (size_t i = 0; i < size; i += 2 * page) VirtualProtect(mem + i, page, PAGE_READONLY, &old);
    std::vector<uint8_t> bytes(size, 0x55);
    check(A->write(at, bytes.data(), bytes.size()) == KILN_OK && !std::memcmp(mem, bytes.data(), size),
          "legacy write spans more than 64 regions");
    bool restored = true;
    for (size_t i = 0; i < size; i += page) {
        VirtualQuery(mem + i, &info, sizeof info);
        restored &= info.Protect == (i / page % 2 ? PAGE_READWRITE : PAGE_READONLY);
    }
    check(restored, "every region of a large legacy write gets its own protection back");
    const uint8_t patch[] = {0x44, 0x44};
    KilnHandle handle = 0;
    const auto guard = [&] { VirtualProtect(mem + page, page, PAGE_READWRITE | PAGE_GUARD, &old); };
    const auto guarded = [&] {
        VirtualQuery(mem + page, &info, sizeof info);
        return (info.Protect & PAGE_GUARD) != 0;
    };
    guard();
    check(A->write(at + page - 1, patch, 2) != KILN_OK && guarded() && mem[page - 1] != patch[0],
          "a raw write cannot bypass a guard on its second page");
    guard();
    check(A->patch(6, at + page - 1, patch, 2, &handle) != KILN_OK && guarded(),
          "even the patch's original read leaves a guard armed");
    VirtualProtect(mem + page, page, PAGE_READWRITE, &old);
    const uint8_t original = mem[page];
    check(A->patch(6, at + page, patch, 2, &handle) == KILN_OK, "patch for restore retry");
    guard();
    check(A->unpatch(handle) != KILN_OK && guarded(), "a blocked restore reports failure and preserves the guard");
    VirtualProtect(mem + page, page, PAGE_READWRITE, &old);
    check(A->unpatch(handle) == KILN_OK && mem[page] == original, "a blocked restore retains the original and handle for retry");
    VirtualFree(mem, 0, MEM_RELEASE);
}

// The range limit on the real members: exactly KILN_HOOKS_CODE_RANGE_MAX (64 KiB) is accepted; one byte more is refused
// with nothing written, and the generation and the remembered range are left alone. game_code_filler makes the
// test's code section longer than that.
void test_code_range_limit() {
    std::puts("-- original code: a range of exactly 64 KiB is accepted, one byte more is refused");
    constexpr size_t cap = KILN_HOOKS_CODE_RANGE_MAX;
    const uintptr_t at = reinterpret_cast<uintptr_t>(kiln::g_image.text);
    check(kiln::g_image.text_size > cap, "the test's code section is longer than 64 KiB",
          std::to_string(kiln::g_image.text_size));
    std::vector<uint8_t> out(cap + 1, 0x55);
    const auto untouched = [&] { return std::all_of(out.begin(), out.end(), [](uint8_t b) { return b == 0x55; }); };
    check(A->read_original(at, out.data(), cap) == KILN_OK && out[cap] == 0x55 &&
              !std::memcmp(out.data(), reinterpret_cast<const void*>(at), cap),
          "read_original accepts exactly 64 KiB");
    std::fill(out.begin(), out.end(), 0x55);
    check(A->read_original(at, out.data(), cap + 1) == KILN_ERR_INVALID_ARGUMENT && untouched(),
          "read_original refuses 64 KiB + 1 and writes nothing");
    uint32_t state = 99;
    uint64_t generation = 0;
    check(A->code_state(at, cap, &state, &generation) == KILN_OK && state <= KILN_CODE_UNKNOWN,
          "code_state accepts exactly 64 KiB");
    const uint64_t kept = generation;
    uint32_t refused_state = 77;
    uint64_t refused_generation = 88;
    check(A->code_state(at, cap + 1, &refused_state, &refused_generation) == KILN_ERR_INVALID_ARGUMENT &&
              refused_state == 77 && refused_generation == 88,
          "code_state refuses 64 KiB + 1 and leaves state and generation alone");
    uint64_t again = 0;
    check(A->code_state(at, cap, &state, &again) == KILN_OK && again == kept,
          "the refused call left the remembered range alone (the same range keeps the generation)");
}

// A first install takes code_state's lock before it reads the target and stops the game's threads. A code_state call
// holds that lock only for its two guarded copies, so a thread the install stops is never one that holds it. An install
// that wrote without the lock fails the checks below; one that stopped threads first and then waited for the lock would
// hang here for good, which is this test's failure too. The same lock makes patch, unpatch and write wait for a reader.
void test_code_lock_order() {
    std::puts("-- original code: installs, patches and write wait for a thread holding code_state's lock; polls during first installs");
    const uintptr_t at = reinterpret_cast<uintptr_t>(&game_asm_code_hold);
    const size_t unstoppable = log_count("could not be opened or stopped");
    snapshot_file(reinterpret_cast<void*>(at));
    uint8_t file[16];
    std::memcpy(file, reinterpret_cast<const void*>(at), sizeof file);
    auto live_is = [&](const uint8_t* bytes) { return !std::memcmp(reinterpret_cast<const void*>(at), bytes, 16); };
    // One writer call, made while another thread holds the lock: it must not return and must not change a byte until
    // the lock is free.
    auto while_held = [&](const char* what, auto&& call) {
        uint8_t before[16];
        std::memcpy(before, reinterpret_cast<const void*>(at), sizeof before);
        std::atomic<int> phase{0};
        std::thread holder([&] {
            auto guard = kiln::hooks::code::registry().lock();
            phase = 1;
            while (phase.load() < 2) Sleep(1);
            guard.unlock();
            // Stay alive until the writer returned: a thread that is ending while an install stops the others cannot
            // always be stopped, and that is another test's failure (test_many_threads_stopped counts those lines).
            while (phase.load() < 3) Sleep(1);
        });
        const bool holding = until([&] { return phase.load() >= 1; });
        std::atomic<bool> returned{false};
        KilnResult rc = KILN_ERR_INTERNAL;
        g_lock_reached = false;
        std::thread writer([&] {
            g_lock_watch = GetCurrentThreadId();
            rc = call();
            returned = true;
        });
        // The writer is at the lock the holder has: from here on it can only wait, so it has not returned and has
        // written nothing. A writer that wrote before taking the lock, or never takes it, fails here (the second at
        // the time limit).
        const bool reached = until([] { return g_lock_reached.load(); });
        const bool waited = holding && reached && !returned.load() && live_is(before);
        phase = 2;
        writer.join();
        g_lock_watch = 0;
        phase = 3;
        holder.join();
        check(waited, (std::string(what) + " waits for a thread that holds code_state's lock: nothing written meanwhile").c_str());
        return rc;
    };
    static int (*continuation)(int) = nullptr;
    static auto handler = +[](int x) { return continuation(x); };
    KilnHandle h = 0;
    const KilnResult installed = while_held("a first install", [&] {
        return A->raw_detour(6, at, nullptr, reinterpret_cast<void*>(handler), reinterpret_cast<void**>(&continuation), &h);
    });
    uint32_t state = 99;
    uint64_t generation = 0;
    check(installed == KILN_OK && !live_is(file) && reinterpret_cast<int (*)(int)>(at)(41) == 42 &&
              A->code_state(at, 16, &state, &generation) == KILN_OK && state == KILN_CODE_MANAGED,
          "...then it installs, and its detour reads MANAGED");
    const uint8_t byte = file[10] ^ 0x7f;
    KilnHandle p = 0;
    check(while_held("patch", [&] { return A->patch(6, at + 10, &byte, 1, &p); }) == KILN_OK &&
              *reinterpret_cast<const uint8_t*>(at + 10) == byte,
          "...then the patch is written");
    check(while_held("unpatch", [&] { return A->unpatch(p); }) == KILN_OK && *reinterpret_cast<const uint8_t*>(at + 10) == file[10],
          "...then the byte is put back");
    check(while_held("write", [&] { return A->write(at + 10, &byte, 1); }) == KILN_OK &&
              *reinterpret_cast<const uint8_t*>(at + 10) == byte,
          "...then write copies its byte");
    A->write(at + 10, file + 10, 1);
    A->revoke(h);

    // Four threads poll code_state on 16 functions while this thread places their first detours (each one stops every
    // other thread) and revokes the links: no poll waits forever, and none sees a half-written jump (UNKNOWN or FOREIGN).
    constexpr int kTargets = 16;
    uintptr_t targets[kTargets];
    for (int i = 0; i < kTargets; ++i) {
        targets[i] = reinterpret_cast<uintptr_t>(game_code_many) + 32 * static_cast<uintptr_t>(i);
        snapshot_file(reinterpret_cast<void*>(targets[i]));
    }
    std::atomic<bool> done{false};
    std::atomic<unsigned> polls{0}, bad{0};
    std::vector<std::thread> pollers;
    for (int k = 0; k < 4; ++k)
        pollers.emplace_back([&, k] {
            for (unsigned n = static_cast<unsigned>(k); !done.load(); ++n) {
                uint32_t s = 99;
                uint64_t g = 0;
                if (A->code_state(targets[n % kTargets], 16, &s, &g) != KILN_OK ||
                    (s != KILN_CODE_ORIGINAL && s != KILN_CODE_MANAGED))
                    ++bad;
                ++polls;
            }
        });
    const bool polling = until([&] { return polls.load() >= 1000; });
    const unsigned first = polls.load();
    unsigned refused = 0;
    static auto many = +[](int x) { return x + 1; };  // the functions' own result; it never calls on
    for (int i = 0; i < kTargets; ++i) {
        const unsigned at_start = polls.load();
        KilnHandle link = 0;
        if (A->raw_detour(6, targets[i], nullptr, reinterpret_cast<void*>(many), nullptr, &link) != KILN_OK ||
            A->revoke(link) != KILN_OK)
            ++refused;
        // the pollers ran again before the next install (a loaded machine may not schedule them otherwise)
        if (!until([&] { return polls.load() > at_start; })) ++refused;
    }
    const unsigned during = polls.load() - first;
    const bool polled = until([&] { return polls.load() >= first + during + 1000; });
    done = true;
    for (auto& t : pollers) t.join();
    bool all_managed = true;
    for (int i = 0; i < kTargets; ++i) {
        uint32_t s = 99;
        uint64_t g = 0;
        all_managed = all_managed && A->code_state(targets[i], 16, &s, &g) == KILN_OK && s == KILN_CODE_MANAGED;
    }
    check(polling && polled, "the 4 pollers ran before and after the installs");
    check(refused == 0 && all_managed, "16 first installs while 4 threads poll code_state: each placed, each MANAGED after");
    check(bad == 0 && during > 0, "the polls during them see only ORIGINAL or MANAGED", std::to_string(bad.load()) + " bad of " +
          std::to_string(polls.load()) + ", " + std::to_string(during) + " during the installs");
    check(log_count("could not be opened or stopped") == unstoppable, "these installs stopped every other thread they listed");
}

// A code_state call that waits for the lock while a first install stops every thread. The install holds the lock from
// before it reads the target until it has written the jump and let the threads run again, so a caller waiting for it
// holds nothing when it is stopped, and it finishes after the install, with the new bytes. The pause inside the
// install (at its read of the file's bytes, after it took the lock and before it stops the threads) makes this
// deterministic: the caller has read the file's bytes, its next step is the lock, and it cannot finish before the
// install does. read_original takes no lock: a call made during the pause returns at once. A lock taken only after the
// threads are stopped would deadlock in test_code_lock_order; an install without the lock fails the checks here.
void test_code_wait_during_stop() {
    std::puts("-- original code: a code_state call waits for the lock while a first install stops every thread");
    const uintptr_t at = reinterpret_cast<uintptr_t>(&game_asm_code_stop);
    snapshot_file(reinterpret_cast<void*>(at));
    uint8_t file[16];
    std::memcpy(file, reinterpret_cast<const void*>(at), sizeof file);
    const size_t unstoppable = log_count("could not be opened or stopped");
    const size_t stops = log_count("hooks: detour on rva");
    struct Original {  // a read_original call made during the pause; it outlives the pause if it ever waits
        std::atomic<bool> done{false};
        KilnResult rc = KILN_ERR_INTERNAL;
        uint8_t bytes[16] = {};
    };
    auto original = std::make_shared<Original>();
    std::atomic<bool> reader_done{false};
    KilnResult reader_rc = KILN_ERR_INTERNAL;
    uint32_t reader_state = 99;
    bool paused = false, reached = false, done_in_pause = true, original_in_pause = false;
    std::thread reader;
    g_pause_reader_read = false;
    g_pause_fn = [&] {  // on the installing thread, inside the install
        paused = true;
        g_lock_reached = false;
        reader = std::thread([&] {
            g_lock_watch = GetCurrentThreadId();
            g_pause_reader = GetCurrentThreadId();
            uint64_t g = 0;
            reader_rc = A->code_state(at, 16, &reader_state, &g);
            reader_done = true;
        });
        reached = until([] { return g_pause_reader_read.load(); });
        // its next step is the lock, which this install holds: once it is there, it can only wait
        reached = until([] { return g_lock_reached.load(); }) && reached;
        done_in_pause = reader_done.load();
        std::thread reading([original, at] {
            original->rc = A->read_original(at, original->bytes, sizeof original->bytes);
            original->done = true;
        });
        until([&] { return original->done.load(); });
        original_in_pause = original->done.load() && original->rc == KILN_OK &&
                            !std::memcmp(original->bytes, file, sizeof file);
        // Joined, it has ended before the install lists the threads (a thread still ending then cannot always be
        // stopped). One that waits for this install's lock is let go instead.
        if (original->done.load()) reading.join();
        else reading.detach();
    };
    g_pause_at = at;
    g_pause_installer = GetCurrentThreadId();
    static int (*continuation)(int) = nullptr;
    static auto handler = +[](int x) { return continuation(x); };
    KilnHandle h = 0;
    const KilnResult installed =
        A->raw_detour(6, at, nullptr, reinterpret_cast<void*>(handler), reinterpret_cast<void**>(&continuation), &h);
    if (reader.joinable()) reader.join();
    g_pause_at = 0;
    g_pause_installer = 0;
    g_pause_reader = 0;
    g_lock_watch = 0;
    g_pause_fn = nullptr;
    check(installed == KILN_OK && paused && reached,
          "the install paused after taking the lock; the caller read the file's bytes meanwhile and reached the lock");
    check(!done_in_pause, "...and could not finish while the install held the lock");
    check(reader_done && reader_rc == KILN_OK && reader_state == KILN_CODE_MANAGED,
          "...it finished after the install and saw the detour (MANAGED)", "state " + std::to_string(reader_state));
    check(log_count("hooks: detour on rva") == stops + 1 && log_count("could not be opened or stopped") == unstoppable,
          "the install stopped every other thread it listed, the waiting caller among them");
    check(original_in_pause, "read_original returned the file's bytes while the install held the lock");
    check(reinterpret_cast<int (*)(int)>(at)(41) == 42 && A->revoke(h) == KILN_OK, "the detour works");
}

void test_raw_chain_9args() {
    std::puts("-- raw links: 9 arguments through a chain of 3, caller() in each link");
    // probe the real return address of each call site before anything is hooked
    g_probe = true;
    callsite_a(1, 1, 1, 1, 1, 1, 1, 1, 1);
    const uintptr_t ret_a = g_probe_ret;
    callsite_b(1, 1, 1, 1, 1, 1, 1, 1, 1);
    const uintptr_t ret_b = g_probe_ret;
    g_probe = false;
    check(ret_a && ret_b && ret_a != ret_b, "probe: two distinct call sites", "a/b differ");

    const uintptr_t target = reinterpret_cast<uintptr_t>(&game_sum9);
    const auto o1 = ord(30, "t/sum9-1"), o2 = ord(20, "t/sum9-2"), o3 = ord(10, "t/sum9-3");
    check(A->raw_detour(6, target, &o1, reinterpret_cast<void*>(&L9<1>::fn), reinterpret_cast<void**>(&L9<1>::orig),
                        &L9<1>::h) == KILN_OK && L9<1>::orig,
          "raw link 1 installed, original set before the first call");
    check(A->raw_detour(6, target, &o2, reinterpret_cast<void*>(&L9<2>::fn), reinterpret_cast<void**>(&L9<2>::orig),
                        &L9<2>::h) == KILN_OK,
          "raw link 2 installed");
    check(A->raw_detour(6, target, &o3, reinterpret_cast<void*>(&L9<3>::fn), reinterpret_cast<void**>(&L9<3>::orig),
                        &L9<3>::h) == KILN_OK,
          "raw link 3 installed");
    take_order();
    g_real = 0;
    const uint64_t r = callsite_a(1, 2, 3, 4, 5, 6, 7, 8, 9);
    const uint64_t want = expect9(1 + 1, 2, 3, 4, 5, 6, 7, 8, 9 + 100);
    check(r == want, "all nine arguments reach the real function (link 2's changes included)",
          std::to_string(r) + " vs " + std::to_string(want));
    check(take_order() == "123" && g_real == 1, "links ran in priority order, the real function once");
    {
        char b[200];
        std::snprintf(b, sizeof b, "want %p, got %p %p %p", reinterpret_cast<void*>(ret_a), reinterpret_cast<void*>(L9<1>::seen),
                      reinterpret_cast<void*>(L9<2>::seen), reinterpret_cast<void*>(L9<3>::seen));
        check(L9<1>::seen == ret_a && L9<2>::seen == ret_a && L9<3>::seen == ret_a,
              "caller() is the game's call site in every link", b);
    }
    check(L9<1>::align == 8 && L9<2>::align == 8 && L9<3>::align == 8,
          "stack alignment at the handlers is the standard one (rsp = 8 mod 16)");
    const uint64_t r2 = callsite_b(9, 8, 7, 6, 5, 4, 3, 2, 1);
    check(r2 == expect9(9 + 1, 8, 7, 6, 5, 4, 3, 2, 1 + 100) && L9<1>::seen == ret_b && L9<3>::seen == ret_b,
          "the other call site is reported correctly");
    take_order();
}

void test_floats() {
    std::puts("-- raw links: float/double arguments and a double return");
    const uintptr_t target = reinterpret_cast<uintptr_t>(&game_fmix);
    const auto o1 = ord(3, "t/fmix-1"), o2 = ord(2, "t/fmix-2"), o3 = ord(1, "t/fmix-3");
    A->raw_detour(6, target, &o1, reinterpret_cast<void*>(&LF<1>::fn), reinterpret_cast<void**>(&LF<1>::orig), &LF<1>::h);
    A->raw_detour(6, target, &o2, reinterpret_cast<void*>(&LF<2>::fn), reinterpret_cast<void**>(&LF<2>::orig), &LF<2>::h);
    A->raw_detour(6, target, &o3, reinterpret_cast<void*>(&LF<3>::fn), reinterpret_cast<void**>(&LF<3>::orig), &LF<3>::h);
    take_order();
    volatile double a = 2.5, d = 3.75;
    volatile float b = 1.5f, e = 4.0f;
    const double r = game_fmix(a, b, 7, d, e);
    const double want = expectF(a + 1.0, b, 7, d + 0.25, e * 2.0f) + 0.5;
    check(std::fabs(r - want) < 1e-9, "xmm0-3 and the stack float survive the chain; the float return passes back",
          std::to_string(r) + " vs " + std::to_string(want));
    check(take_order() == "123", "float links ran in order");
}

void test_structured() {
    std::puts("-- detour2: 9 integer arguments (stack arguments included) with the caller");
    const uintptr_t target = reinterpret_cast<uintptr_t>(&game_sum9);
    // a structured link in front of the raw ones (priority 40) and one behind them (priority 0)
    const auto front = ord(40, "t/sum9-s-front"), back = ord(0, "t/sum9-s-back");
    KilnHandle hf = 0, hb = 0;
    check(A->detour2(6, target, &front, 9, &s2_fn, reinterpret_cast<void*>('S'), &hf) == KILN_OK, "detour2 installed (front)");
    check(A->detour2(6, target, &back, 9, &s2_fn, reinterpret_cast<void*>('s'), &hb) == KILN_OK, "detour2 installed (back)");
    check(A->detour2(6, target, &back, 13, &s2_fn, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT,
          "detour2 refuses more than 12 arguments");
    take_order();
    g_probe = false;
    const uint64_t r = callsite_a(1, 2, 3, 4, 5, 6, 7, 8, 9);
    // chain: S (front) -> 1 -> 2 -> 3 -> s (back) -> real. Structured links add +1000 to arg 8, +1 to arg 2, +1 return.
    const uint64_t want = expect9(1 + 1, 2, 3 + 2, 4, 5, 6, 7, 8, 9 + 100 + 2000) + 2;
    check(r == want, "structured links in a mixed chain change stack arguments and the return",
          std::to_string(r) + " vs " + std::to_string(want));
    check(take_order() == "S123s", "structured links ran at their priority among the raw ones");
    check(g_s2_caller != 0 && g_s2_caller == L9<1>::seen, "KilnHookCall2.caller is the game's call site");
    A->revoke(hf);
    A->revoke(hb);
    take_order();
    const uint64_t r2 = callsite_a(1, 2, 3, 4, 5, 6, 7, 8, 9);
    check(r2 == expect9(1 + 1, 2, 3, 4, 5, 6, 7, 8, 9 + 100) && take_order() == "123", "revoking them leaves the raw chain");
}

void test_ordering() {
    std::puts("-- ordering: priority, registration order, before/after owners, an unsatisfiable constraint");
    // owners: 1 = service:kiln-chat.dll ("kiln.chat"), 2 = plugin:kiln-emf.dll ("kiln.emf"), 3 = emf:coolmod,
    //         4 = native:alpha, 5 = native:beta
    take_order();
    {
        const uintptr_t t = reinterpret_cast<uintptr_t>(&game_ord1);
        add_ord<0>(t, 4, 0);
        add_ord<1>(t, 4, 10);
        add_ord<2>(t, 5, 5);
        add_ord<3>(t, 5, 5);  // same priority as c: registration order
        game_ord1(1);
        check(take_order() == "bcda", "priority first (higher runs first), then registration order", "bcda");
    }
    {
        const uintptr_t t = reinterpret_cast<uintptr_t>(&game_ord2);
        add_ord<0>(t, 1, 0);                          // a: kiln.chat
        add_ord<1>(t, 2, 100, nullptr, "kiln.chat");  // b: kiln-emf, must run after kiln.chat despite priority 100
        add_ord<2>(t, 3, 50);                         // c
        game_ord2(1);
        const std::string got = take_order();
        check(got == "cab", "after=\"kiln.chat\" beats priority: kiln-emf's link follows kiln.chat's", got);
    }
    {
        const uintptr_t t = reinterpret_cast<uintptr_t>(&game_ord3);
        add_ord<0>(t, 4, 0, "native:beta");   // a before beta's link
        add_ord<1>(t, 5, 99);                 // b: beta, high priority
        add_ord<2>(t, 6, 50);                 // c
        game_ord3(1);
        const std::string got = take_order();
        check(got == "acb" || got == "cab", "before=\"native:beta\": alpha's link precedes beta's despite priority", got);
        check(got.find('a') < got.find('b'), "a before b");
    }
    {
        const uintptr_t t = reinterpret_cast<uintptr_t>(&game_ord4);
        add_ord<0>(t, 4, 0, "native:beta");   // a before b
        add_ord<1>(t, 5, 0, "native:alpha");  // b before a: contradicts a's constraint, dropped
        game_ord4(1);
        const std::string got = take_order();
        check(got == "ab", "a contradictory constraint is dropped; the earlier one holds", got);
        check(log_has("contradicts an earlier constraint"), "the dropped constraint is logged");
    }
}

// ---- gfz-order: a link that also answers to other owner names (kiln.gate.functions' multiplexer link)
// kiln.gate.functions hooks a cataloged function with one link (owner 0, "kiln") and names the Kiln services subscribed
// there with chain::add_alias, so a link that orders itself after "kiln.chat" (the docs' example) still runs after
// kiln.chat's handlers, as it did when kiln.chat had a link of its own.
std::vector<std::string> aliases_of(uintptr_t target, const std::string& label) {
    for (const auto& ti : chain::targets())
        if (ti.address == target)
            for (const auto& l : ti.links)
                if (l.label == label) return l.aliases;
    return {"(no such link)"};
}

void test_link_aliases() {
    std::puts("-- add_alias: before/after naming an owner match a link that answers to it");
    // owners: 0 = kiln (the multiplexer), 1 = service:kiln-chat.dll ("kiln.chat"), 3 = emf:coolmod, 4 = native:alpha,
    //         5 = native:beta, 9 = service:kiln-world.dll ("kiln.world")
    take_order();
    const uintptr_t t = reinterpret_cast<uintptr_t>(&game_ord6);
    const KilnHandle ha = add_ord<0>(t, 3, 100, nullptr, "kiln.chat");  // a: a mod, after kiln.chat
    const KilnHandle hb = add_ord<1>(t, 0, 0);                         // b: the multiplexer link
    const KilnHandle hc = add_ord<2>(t, 4, 50);                        // c
    const KilnHandle hd = add_ord<3>(t, 5, -50, "kiln.world");         // d: before kiln.world
    check(ha && hb && hc && hd, "four links are installed");
    game_ord6(1);
    std::string got = take_order();
    check(got == "acbd", "nobody answers to kiln.chat or kiln.world yet: priority alone", got);

    const size_t debug_before = log_count("also answers to \"kiln.chat\"");
    check(chain::add_alias(hb, "service:kiln-chat.dll") == KILN_OK, "add_alias: the link answers to kiln.chat");
    game_ord6(1);
    got = take_order();
    check(got == "cbad", "a's after=\"kiln.chat\" now orders it after the multiplexer link; c, b and d keep their order", got);
    check(log_count("also answers to \"kiln.chat\" in before/after (the chain was re-sorted)") == debug_before + 1,
          "kiln.log: the alias and the re-sort");
    check(chain::add_alias(hb, "kiln.chat") == KILN_OK && chain::add_alias(hb, "plugin:kiln-chat") == KILN_OK &&
              chain::add_alias(hb, "kiln") == KILN_OK,
          "add_alias: the same name again (any spelling) and the link's own owner are accepted");
    check(aliases_of(t, "ordb") == std::vector<std::string>{"kiln.chat"}, "...and add nothing");
    game_ord6(1);
    got = take_order();
    check(got == "cbad", "...and move nothing", got);

    check(chain::add_alias(hb, "service:kiln-world.dll") == KILN_OK, "add_alias: a second service");
    game_ord6(1);
    got = take_order();
    check(got == "cdba", "d's before=\"kiln.world\" now orders it before the multiplexer link (and so before a)", got);
    check(aliases_of(t, "ordb") == std::vector<std::string>{"kiln.chat", "kiln.world"}, "targets(): the link's aliases");
    {
        const json map = json::parse(chain::map_text({}, "test"), nullptr, false);
        bool found = false;
        if (map.is_object() && map.contains("targets"))
            for (const auto& jt : map["targets"])
                for (const auto& jl : jt.value("links", json::array()))
                    if (jl.value("label", "") == "ordb")
                        found = jl.value("aliases", json::array()) == json::array({"kiln.chat", "kiln.world"});
        check(found, "hooks.json: the link's \"aliases\"");
        bool none_elsewhere = true;
        if (map.is_object() && map.contains("targets"))
            for (const auto& jt : map["targets"])
                for (const auto& jl : jt.value("links", json::array()))
                    if (jl.value("label", "") != "ordb" && jl.contains("aliases")) none_elsewhere = false;
        check(none_elsewhere, "hooks.json: links without aliases have no \"aliases\" key");
    }

    check(chain::add_alias(0, "kiln.chat") == KILN_ERR_NOT_FOUND, "add_alias: no such link");
    check(chain::add_alias(hb, "") == KILN_ERR_INVALID_ARGUMENT, "add_alias: an empty name");

    // capped: kMaxAliases per link; more are refused once, with a warning (names are normalised: "native:" goes)
    for (size_t i = aliases_of(t, "ordb").size(); i < chain::kMaxAliases; ++i)
        chain::add_alias(hb, "native:y" + std::to_string(i));
    check(aliases_of(t, "ordb").size() == chain::kMaxAliases, "add_alias: up to kMaxAliases");
    check(chain::add_alias(hb, "native:over") == KILN_ERR_UNAVAILABLE && chain::add_alias(hb, "native:over2") == KILN_ERR_UNAVAILABLE &&
              log_count("aliases; \"over\" and later ones are not added") == 1 && log_count("\"over2\"") == 0,
          "add_alias: one more is refused, logged once");
    check(chain::add_alias(hb, "kiln.chat") == KILN_OK, "...an alias it has is still fine");
    game_ord6(1);
    got = take_order();
    check(got == "cdba", "...and the order holds", got);

    // calls keep running while aliases re-sort the chain under them: the real function runs and its result comes back
    // on every call (a call in flight may skip a link or run one twice, as for any install; hooks.md, Order)
    {
        const uintptr_t t8 = reinterpret_cast<uintptr_t>(&game_ord8);
        const KilnHandle hs[] = {add_ord<6>(t8, 4, 100, nullptr, "s1"), add_ord<7>(t8, 5, 100, nullptr, "s2"),
                                 add_ord<8>(t8, 6, 100, nullptr, "s3"), add_ord<9>(t8, 7, 100, nullptr, "s4")};
        std::atomic<bool> stop{false};
        std::atomic<int> calls{0}, bad{0};
        std::thread caller([&] {
            while (!stop.load(std::memory_order_acquire)) {
                if (game_ord8(2) != 2 * 3 + 8) bad.fetch_add(1);
                calls.fetch_add(1);
            }
        });
        // the caller has to be calling through each round's re-sorts (bounded: 1 s per wait)
        auto wait_calls = [&](int n) {
            for (int i = 0; i < 20000 && calls.load() < n; ++i) std::this_thread::sleep_for(std::chrono::microseconds(50));
        };
        wait_calls(1);
        int placed = 0;
        for (int round = 0; round < 40; ++round) {
            const KilnHandle hm = add_ord<10>(t8, 0, 0);  // a revival from the second round on: no aliases
            auto ch = chain::chain_of(t8);
            const bool last = ch.size() == 5 && ch.back() == hm;  // the four links at priority 100 run first
            const int seen = calls.load();
            for (const char* s : {"s1", "s2", "s3", "s4"}) chain::add_alias(hm, s);
            ch = chain::chain_of(t8);
            if (last && ch.size() == 5 && ch.front() == hm) ++placed;  // each "after sN" now follows it
            wait_calls(seen + 2);
            A->revoke(hm);
        }
        stop.store(true, std::memory_order_release);
        caller.join();
        take_order();
        check(placed == 40, "each round: last by priority, first once it answers to s1..s4", std::to_string(placed) + "/40");
        check(bad.load() == 0 && calls.load() > 0, "calls stay correct while aliases re-sort the chain",
              std::to_string(calls.load()) + " calls, " + std::to_string(bad.load()) + " wrong");
        for (KilnHandle h : hs) A->revoke(h);
    }

    // revoked, then installed again (a revival: same owner, label and handler): a new incarnation without aliases
    check(A->revoke(hb) == KILN_OK && chain::add_alias(hb, "kiln.npcai") == KILN_ERR_NOT_FOUND,
          "add_alias: a revoked link's handle is refused");
    const KilnHandle hb2 = add_ord<1>(t, 0, 0);
    check(hb2 && hb2 != hb && aliases_of(t, "ordb").empty(), "a revived link starts without aliases");
    game_ord6(1);
    got = take_order();
    check(got == "acbd", "...and orders by priority again", got);

    // A link's own pins may name a service that later answers to it (the catalog's gameplay.terraformImpact link is
    // after kiln.rules, and kiln.rules subscribes there): still no edge to itself, and still after kiln.rules' own link.
    const uintptr_t t7 = reinterpret_cast<uintptr_t>(&game_ord7);
    const KilnHandle hp = add_ord<4>(t7, 0, 0, nullptr, "kiln.chat");  // e: the multiplexer link, after kiln.chat
    const KilnHandle hq = add_ord<5>(t7, 1, -10);                      // f: kiln.chat's own link
    const size_t warned = log_count("contradicts an earlier constraint");
    game_ord7(1);
    got = take_order();
    check(hp && hq && got == "fe", "after=\"kiln.chat\" beats priority", got);
    check(chain::add_alias(hp, "kiln.chat") == KILN_OK, "add_alias: the link answers to a name its own after names");
    game_ord7(1);
    got = take_order();
    check(got == "fe" && log_count("contradicts an earlier constraint") == warned,
          "it still runs after kiln.chat's own link; no edge to itself, no warning", got);

    for (KilnHandle h : {ha, hb2, hc, hd, hp, hq}) A->revoke(h);
    take_order();
    check(game_ord6(2) == 2 * 3 + 6 && game_ord7(2) == 2 * 3 + 7 && take_order().empty(), "all revoked: the real functions alone");
}

// ---- ur8 finding 5: mods of different engines hooking one function: the newest detour runs first
void test_newest_first() {
    std::puts("-- KILN_HOOK_NEWEST_FIRST: equal-priority mod links of different engines run newest first");
    // owners: 3 = emf:coolmod, 8 = emf:mody (two EMF mods), 7 = shroudtopia:modx; 4/5/6 = other owners
    take_order();
    const uintptr_t t = reinterpret_cast<uintptr_t>(&game_ord5);
    constexpr uint32_t F = KILN_HOOK_NEWEST_FIRST;
    const KilnHandle ha = add_ord_flags<0>(t, 3, 1, F);  // a: first
    const KilnHandle hb = add_ord_flags<1>(t, 7, 1, F);  // b: a Shroudtopia mod, second (installed again below)
    const KilnHandle hc = add_ord_flags<2>(t, 8, 1, F);  // c: another EMF mod, third
    check(ha && hb && hc, "the three links are installed");
    (void)hb;
    game_ord5(1);
    std::string got = take_order();
    check(got == "cba", "three mod links of three owners at one priority: the newest runs first, as layered detours did", got);

    // Kiln's own links (priority 0), a link without the flag at the mods' priority, and a higher priority
    const KilnHandle hd = add_ord<3>(t, 4, 0);                   // d: priority 0, no flag
    const KilnHandle he = add_ord_flags<4>(t, 5, 1, 0);          // e: the mods' priority, no flag
    const KilnHandle hf = add_ord_flags<5>(t, 5, 2, F);          // f: higher priority
    game_ord5(1);
    got = take_order();
    check(got == "fcbaed", "priority first; at one priority the flagged links (newest first) precede the others (registration order)", got);

    // installing the oldest again (revoke, then the same install: a revival) makes it the newest
    A->revoke(ha);
    const KilnHandle ha2 = add_ord_flags<0>(t, 3, 1, F);
    game_ord5(1);
    got = take_order();
    check(ha2 && got == "facbed", "a revived link counts as the newest", got);
    // installing a live link again (replaces it in place) does too
    const KilnHandle hb2 = add_ord_flags<1>(t, 7, 1, F);
    game_ord5(1);
    got = take_order();
    check(hb2 && got == "fbaced", "a link installed again in place counts as the newest", got);

    // a plugin built before `flags` existed passes the smaller KilnHookOrder: the flag is not read, the link is a plain one
    const KilnHandle hg = add_ord_flags<6>(t, 6, 1, F, static_cast<uint32_t>(offsetof(KilnHookOrder, flags)));
    game_ord5(1);
    got = take_order();
    check(hg && got == "fbacegd", "an order without the flags field (older size) is read as before: no flag", got);

    for (KilnHandle h : {hb2, ha2, hc, hd, he, hf, hg}) A->revoke(h);
    take_order();
    check(game_ord5(2) == 2 * 3 + 5 && take_order().empty(), "all revoked: the real function alone");
}

void test_mid() {
    std::puts("-- mid links: at a function entry, in the middle of a function, beside raw links, xmm preserved");
    auto* fe = reinterpret_cast<int (*)(int)>(&game_asm_mid);
    static KilnHandle h1 = 0;
    static std::atomic<uintptr_t> top_of_stack{0}, mid_caller{0};
    static void* walk[32] = {};
    static USHORT walk_n = 0;
    static auto cb1 = +[](KilnRegisters* r, void*) {
        mid_caller = A->caller(h1);
        ran('M');
        r->rcx += 10;
        top_of_stack = *reinterpret_cast<uintptr_t*>(r->rsp);  // the hooked function's return address
        walk_n = RtlCaptureStackBackTrace(0, 32, walk, nullptr);  // unwinds through kiln_hk_mid's realigned frame
    };
    const auto o = ord(0, "t/mid-entry");
    check(A->mid2(6, reinterpret_cast<uintptr_t>(&game_asm_mid), &o, cb1, nullptr, &h1) == KILN_OK, "mid2 installed at an entry");
    take_order();
    check(fe(41) == 52 && take_order() == "M", "a mid hook at a function entry changes an argument register");
    check(top_of_stack != 0 && top_of_stack == mid_caller,
          "ctx.rsp is the hooked code's rsp: [rsp] is the return address caller() reports");
    {
        bool found = false;
        for (USHORT i = 0; i < walk_n; ++i) found = found || reinterpret_cast<uintptr_t>(walk[i]) == top_of_stack;
        check(found, "a stack walk from a mid handler unwinds through kiln_hk_mid to the game's caller",
              std::to_string(walk_n) + " frames");
    }

    // beside a raw link on the same target (priority decides: raw first)
    static int (*orig3)(int) = nullptr;
    static auto raw3 = +[](int x) -> int {
        ran('R');
        return orig3(x + 1);
    };
    const auto oraw = ord(5, "t/mid3-raw"), omid = ord(0, "t/mid3-mid");
    check(A->raw_detour(6, reinterpret_cast<uintptr_t>(&game_asm_mid3), &oraw, reinterpret_cast<void*>(raw3),
                        reinterpret_cast<void**>(&orig3), nullptr) == KILN_OK,
          "a raw link on the target");
    static auto cb3 = +[](KilnRegisters* r, void*) {
        ran('m');
        r->rcx += 100;
    };
    check(A->mid2(6, reinterpret_cast<uintptr_t>(&game_asm_mid3), &omid, cb3, nullptr, nullptr) == KILN_OK,
          "a mid link on the same target (supported: they share one physical detour)");
    take_order();
    const int v = game_asm_mid3(0);
    check(v == 102 && take_order() == "Rm", "raw then mid on one target: 0 +1 (raw) +100 (mid) +1 (function)", std::to_string(v));

    // the middle of a function: offset 5 (mov eax,ecx), stack not at the usual alignment, first call of a new thread
    static auto cb2 = +[](KilnRegisters* r, void*) {
        ran('x');
        r->rcx += 1;
    };
    uint8_t* mid_at = reinterpret_cast<uint8_t*>(&game_asm_mid2) + 5;
    check(A->mid(6, reinterpret_cast<uintptr_t>(mid_at), 0, cb2, nullptr, nullptr) == KILN_OK, "v1 mid installed mid-function");
    take_order();
    int got = 0;
    std::string order_in_thread;
    std::thread t([&] {
        got = reinterpret_cast<int (*)(int)>(&game_asm_mid2)(41);  // this thread's first hooked call: kiln_hk_slow at a mid-function point
    });
    t.join();
    check(got == 43 && take_order() == "x", "mid hook in the middle of a function, first call of a fresh thread", std::to_string(got));

    // xmm registers across a mid link: the handler clobbers them, the context restores them
    static auto clobber = +[](KilnRegisters*, void*) {
        ran('c');
        volatile double x = 1.25;
        for (int i = 0; i < 4; ++i) x = x * 1.5 + std::sqrt(x);
    };
    const auto oc = ord(1000, "t/fmix-clobber");
    check(A->mid2(6, reinterpret_cast<uintptr_t>(&game_fmix), &oc, clobber, nullptr, nullptr) == KILN_OK, "mid link on the float function");
    take_order();
    volatile double a = 2.5, d = 3.75;
    volatile float b = 1.5f, e = 4.0f;
    const double r = game_fmix(a, b, 7, d, e);
    const double want = expectF(a + 1.0, b, 7, d + 0.25, e * 2.0f) + 0.5;
    check(std::fabs(r - want) < 1e-9 && take_order() == "c123", "xmm0-3 and flags survive a mid link", std::to_string(r));
}

// Two mid links on one place, as kiln.visuals' dynamic_render_model links (hide at priority 0, creature model at -100):
// one detour, the order is the priority's whatever the install order, and dropping either leaves the other.
void test_two_mid_links_one_place() {
    std::puts("-- two mid links on one place: one detour, priority order, either one can go");
    static std::atomic<int> seen_by_first{0};
    static auto first = +[](KilnRegisters* r, void*) {
        ran('h');
        seen_by_first = static_cast<int>(r->rcx);  // the register as the game left it
    };
    static auto second = +[](KilnRegisters* r, void*) {
        ran('m');
        r->rcx += 100;
    };
    const auto high = ord(0, "t/two-hide"), low = ord(-100, "t/two-model");
    const auto links_at = [](uintptr_t at) -> size_t {
        for (const auto& t : chain::targets())
            if (t.address == at) return t.links.size();
        return 0;
    };
    auto* fn = reinterpret_cast<int (*)(int)>(&game_asm_two);
    const auto at = reinterpret_cast<uintptr_t>(&game_asm_two);
    KilnHandle hm = 0, hh = 0;
    check(A->mid2(6, at, &low, second, nullptr, &hm) == KILN_OK && A->mid2(6, at, &high, first, nullptr, &hh) == KILN_OK,
          "the lower one installed first, then the higher one");
    check(links_at(at) == 2, "one hooked place with both links");
    take_order();
    int got = fn(1);
    check(got == 102 && take_order() == "hm" && seen_by_first == 1,
          "the higher priority runs first and sees the game's register, then the other changes it", std::to_string(got));
    check(A->revoke(hh) == KILN_OK, "the first link goes");
    take_order();
    got = fn(1);
    check(got == 102 && take_order() == "m", "the other still works", std::to_string(got));
    check(A->mid2(6, at, &high, first, nullptr, &hh) == KILN_OK && A->revoke(hm) == KILN_OK, "back, then the second goes");
    take_order();
    got = fn(1);
    check(got == 2 && take_order() == "h", "the first still works", std::to_string(got));
    check(A->revoke(hh) == KILN_OK && fn(1) == 2 && take_order().empty(), "both gone: the game's own function");

    // the same by owner unload, in both orders
    auto* fo = reinterpret_cast<int (*)(int)>(&game_asm_two_owners);
    const auto ato = reinterpret_cast<uintptr_t>(&game_asm_two_owners);
    for (const KilnOwner gone : {KilnOwner{61}, KilnOwner{62}}) {
        const KilnOwner stays = gone == 61 ? 62 : 61;
        KilnHandle a = 0, b = 0;
        check(A->mid2(61, ato, &high, first, nullptr, &a) == KILN_OK && A->mid2(62, ato, &low, second, nullptr, &b) == KILN_OK,
              "one link each of two owners");
        A->revoke_owner(gone);
        take_order();
        const int v = fo(1);
        check(take_order() == (stays == 61 ? "h" : "m") && v == (stays == 61 ? 2 : 102),
              "unloading one owner leaves the other's link working", std::to_string(v));
        A->revoke_owner(stays);
    }
}

void test_mid_registers_and_flags() {
    std::puts("-- mid links keep every register and the flags (also on a thread's first call)");
    static auto flags_cb = +[](KilnRegisters*, void*) {
        ran('f');
        volatile int x = 0;  // plain code that is sure to write the flags
        for (int i = 0; i < 3; ++i) x = x + 1 - 7 * (x > 5);
    };
    const auto of = ord(0, "t/flags");
    check(A->mid2(6, reinterpret_cast<uintptr_t>(&game_asm_flags_hook), &of, flags_cb, nullptr, nullptr) == KILN_OK,
          "mid link between a cmp and its consumer");
    take_order();
    int a = -1, b = -1;
    std::thread t1([&] { a = game_asm_flags(5); });  // first hooked call of the thread: slow path with live flags
    t1.join();
    std::thread t2([&] { b = game_asm_flags(4); });
    t2.join();
    check(a == 1 && b == 0, "flags survive the entry stub's slow path and the context capture", std::to_string(a) + "," + std::to_string(b));
    take_order();

    static auto regs_cb = +[](KilnRegisters* r, void*) {
        ran('r');
        volatile double x = 1.0;
        for (int i = 0; i < 5; ++i) x = x * 1.1 + std::sqrt(x);  // clobbers xmm0-5
        r->r13 = 0x5556;                                           // a write-back
    };
    const auto orr = ord(0, "t/regs");
    check(A->mid2(6, reinterpret_cast<uintptr_t>(&game_asm_regs_hook), &orr, regs_cb, nullptr, nullptr) == KILN_OK, "mid link in a register-heavy function");
    int rr = -1;
    std::thread t3([&] { rr = game_asm_regs(0); });
    t3.join();
    check(rr == 1 && take_order() == "r", "rbx/rsi/rdi/r8-r15/rdx intact, and a handler's write to r13 takes effect");
    A->revoke_owner(6);
}

void test_v1_compat() {
    std::puts("-- v1: detour (4 args, now forwards every argument), mid, stats, revoke, v1 + raw on one target");
    static int calls = 0;
    static auto v1fn = +[](KilnHookCall* c, void*) -> uintptr_t {
        ++calls;
        ran('V');
        c->args[0] += 1;
        return A->call_original(c) + 1000000;
    };
    const uintptr_t target = reinterpret_cast<uintptr_t>(&game_v1);
    KilnHandle hv = 0;
    check(A->detour(6, target, 5, v1fn, nullptr, &hv) == KILN_OK && hv, "v1 detour installed");
    static uint64_t (*orig_r)(uint64_t, uint64_t, uint64_t, uint64_t, uint64_t, uint64_t) = nullptr;
    static auto rawfn = +[](uint64_t a, uint64_t b, uint64_t c, uint64_t d, uint64_t e, uint64_t f) -> uint64_t {
        ran('R');
        return orig_r(a, b, c + 1, d, e, f);
    };
    const auto o = ord(1, "t/v1-raw");
    check(A->raw_detour(6, target, &o, reinterpret_cast<void*>(rawfn), reinterpret_cast<void**>(&orig_r), nullptr) == KILN_OK,
          "a raw link on the same target");
    take_order();
    const uint64_t r = game_v1(1, 2, 3, 4, 5, 6);
    check(r == (1 + 1) + 10 * 2 + 100 * (3 + 1) + 1000 * 4 + 10000 * 5 + 100000 * 6 + 1000000,
          "v1 + raw share the physical detour; arguments past the 4th reach the original", std::to_string(r));
    check(take_order() == "VR", "v1 (priority 5) ran before the raw link (priority 1)");
    KilnHooksStats st{};
    st.size = sizeof st;
    const bool stats_ok = A->stats(&st) == KILN_OK;
    check(stats_ok && st.handlers > 0 && st.raw_links > 0 && st.detour_calls > 0 && st.targets > 0,
          "stats: v2 fields filled", "raw=" + std::to_string(st.raw_links) + " targets=" + std::to_string(st.targets));
    struct V1Stats {  // the v1 layout (a v1 caller passes this size)
        uint32_t size, a, b, c, d;
        uint64_t e, f;
    } old{};
    old.size = sizeof old;
    check(A->stats(reinterpret_cast<KilnHooksStats*>(&old)) == KILN_OK && old.c == st.handlers,
          "stats: a v1-sized struct still works");
    check(A->revoke(hv) == KILN_OK && A->revoke(hv) == KILN_ERR_NOT_FOUND, "revoke a v1 link, twice");
    take_order();
    game_v1(1, 2, 3, 4, 5, 6);
    check(take_order() == "R", "the revoked v1 link is gone");
    // v1 patch handles still revoke through the same function
    static uint8_t scratch[8] = {1, 2, 3, 4, 5, 6, 7, 8};
    const uint8_t patch[2] = {9, 9};
    KilnHandle hp = 0;
    check(A->patch(6, reinterpret_cast<uintptr_t>(scratch), patch, 2, &hp) == KILN_OK && scratch[0] == 9, "patch applied");
    check(A->revoke(hp) == KILN_OK && scratch[0] == 1 && scratch[1] == 2, "revoke() of a patch handle restores the bytes");
}

void test_continuation_after_revoke() {
    std::puts("-- a revoked link's continuation stays safe");
    const uintptr_t t = reinterpret_cast<uintptr_t>(&game_fault);
    static uint64_t (*orig_a)(uint64_t) = nullptr;
    static uint64_t (*orig_b)(uint64_t) = nullptr;
    static auto fa = +[](uint64_t x) -> uint64_t { ran('a'); return orig_a(x); };
    static auto fb = +[](uint64_t x) -> uint64_t { ran('b'); return orig_b(x + 100); };
    KilnHandle ha = 0, hb = 0;
    const auto oa = ord(10, "t/fault-a"), ob = ord(5, "t/fault-b");
    A->raw_detour(6, t, &oa, reinterpret_cast<void*>(fa), reinterpret_cast<void**>(&orig_a), &ha);
    A->raw_detour(6, t, &ob, reinterpret_cast<void*>(fb), reinterpret_cast<void**>(&orig_b), &hb);
    take_order();
    check(game_fault(1) == 102 && take_order() == "ab", "baseline");
    A->revoke(ha);
    take_order();
    // a handler that still holds `orig_a` (a's continuation) calls it after the revoke: it forwards to b, then the function
    check(orig_a(1) == 102 && take_order() == "b", "the revoked link's continuation forwards to the next live link");
    A->revoke(hb);
    take_order();
    check(orig_a(1) == 2 && take_order().empty(), "...and to the real function once nothing is left");
    check(game_fault(1) == 2, "an empty chain just calls the real function");
    A->revoke_owner(6);  // owner 6 owns most test links: no crash, idempotent
    A->revoke_owner(6);
    check(game_fault(7) == 8, "revoke_owner is idempotent and leaves the original reachable");
}

void test_faults_and_exceptions() {
    std::puts("-- faults and exceptions");
    // structured handler faults before calling the original: disabled, the original still runs exactly once
    {
        const uintptr_t t = reinterpret_cast<uintptr_t>(&game_stress);
        static auto bad = +[](KilnHookCall2* c, void*) -> uintptr_t {
            ran('B');
            *static_cast<volatile int*>(nullptr) = 1;
            return A->call_original2(c);
        };
        static auto good = +[](KilnHookCall2* c, void*) -> uintptr_t {
            ran('G');
            return A->call_original2(c);
        };
        KilnHandle hb = 0;
        const auto ob = ord(10, "t/stress-bad"), og = ord(5, "t/stress-good");
        A->detour2(6, t, &ob, 1, bad, nullptr, &hb);
        A->detour2(6, t, &og, 1, good, nullptr, nullptr);
        take_order();
        g_real = 0;
        const uint64_t r = game_stress(5);
        check(r == 16 && g_real == 1 && take_order() == "BG", "a faulting structured handler is disabled; the chain continues, once",
              std::to_string(r));
        check(log_has("faulted") && log_has("was disabled"), "the fault is logged");
        take_order();
        check(game_stress(5) == 16 && take_order() == "G", "the disabled link is skipped afterwards");
        A->revoke_owner(6);
    }
    // a structured handler that faults AFTER calling the original: the original is not run a second time
    {
        const uintptr_t t = reinterpret_cast<uintptr_t>(&game_nested);
        static auto late = +[](KilnHookCall2* c, void*) -> uintptr_t {
            const uintptr_t r = A->call_original2(c);
            ran('L');
            *static_cast<volatile int*>(nullptr) = 1;
            return r + 1;
        };
        KilnHandle hl = 0;
        const auto ol = ord(10, "t/nested-late");
        A->detour2(6, t, &ol, 1, late, nullptr, &hl);
        take_order();
        g_real = 0;
        const uint64_t r = game_nested(3);
        // game_nested runs once and calls game_stress once: 2 real executions; value = stress(3) + 1 = 11
        check(r == 11 && g_real == 2 && take_order() == "L", "a handler that faults after calling the original does not run it twice",
              std::to_string(r) + " real=" + std::to_string(g_real.load()));
        A->revoke_owner(6);
    }
    // exception thrown by the game function, through raw + structured + raw links
    {
        const uintptr_t t = reinterpret_cast<uintptr_t>(&game_throw);
        static int (*oa)(int) = nullptr;
        static int (*ob)(int) = nullptr;
        static auto ra = +[](int x) -> int { ran('1'); return oa(x); };
        static auto rb = +[](int x) -> int { ran('3'); return ob(x); };
        static auto sf = +[](KilnHookCall2* c, void*) -> uintptr_t { ran('2'); return A->call_original2(c); };
        KilnHandle hs = 0;
        const auto o1 = ord(30, "t/throw-1"), o2 = ord(20, "t/throw-2"), o3 = ord(10, "t/throw-3");
        A->raw_detour(6, t, &o1, reinterpret_cast<void*>(ra), reinterpret_cast<void**>(&oa), nullptr);
        A->detour2(6, t, &o2, 1, sf, nullptr, &hs);
        A->raw_detour(6, t, &o3, reinterpret_cast<void*>(rb), reinterpret_cast<void**>(&ob), nullptr);
        take_order();
        int caught = 0;
        try {
            game_throw(1);
        } catch (int v) {
            caught = v;
        }
        check(caught == 42 && take_order() == "123", "a C++ exception thrown by the game unwinds through raw and structured links");
        check(game_throw(0) == 7, "the chain still works afterwards");
        take_order();
        std::string info;
        KilnHandle probe = hs;
        check(A->revoke(probe) == KILN_OK, "the structured link was still live (the exception was not blamed on it)");
        A->revoke_owner(6);
    }
    // a hardware fault in the game function itself is not the handler's: it reaches the caller's SEH handler
    {
        const uintptr_t t = reinterpret_cast<uintptr_t>(&game_av);
        static auto sf = +[](KilnHookCall2* c, void*) -> uintptr_t { ran('s'); return A->call_original2(c); };
        KilnHandle hs = 0;
        const auto o = ord(1, "t/av-s");
        A->detour2(6, t, &o, 1, sf, nullptr, &hs);
        take_order();
        DWORD code = 0;
        const int r = call_av(1, &code);
        check(r == -1 && code == EXCEPTION_ACCESS_VIOLATION && take_order() == "s",
              "an access violation inside the game function reaches the caller's handler", "code=" + std::to_string(code));
        check(call_av(0, &code) == 7, "...and the structured link is still active (not disabled)");
        A->revoke_owner(6);
    }
}

void test_foreign() {
    std::puts("-- foreign hooks: before Kiln (chained, recorded) and over Kiln (detected, never unhooked)");
    // before: another engine's E9 jmp is on the function when Kiln hooks it
    {
        auto* f = reinterpret_cast<uint8_t*>(&game_asm_fb);
        snapshot_file(f);
        foreign_hook(f, reinterpret_cast<void*>(&foreign_detour_fb), &g_fb_tramp);
        {   // what sigdb saw at resolve time: the live bytes of a symbol that differ from the file's
            kiln::sigdb::LiveDiff d;
            d.symbol = "fake/Fb";
            d.address = reinterpret_cast<uintptr_t>(f);
            d.at = d.address;
            d.bytes_ok = true;
            std::memcpy(d.bytes, f, 16);
            d.by = "jmp to test";
            g_live_diffs.push_back(d);
        }
        take_order();
        check(reinterpret_cast<int (*)(int)>(f)(41) == 42 && take_order() == "F", "the other engine's hook alone");
        static int (*orig)(int) = nullptr;
        static auto fn = +[](int x) -> int { ran('K'); return orig(x); };
        const auto o = ord(0, "t/fb");
        KilnHandle h = 0;
        check(A->raw_detour(6, reinterpret_cast<uintptr_t>(f), &o, reinterpret_cast<void*>(fn), reinterpret_cast<void**>(&orig), &h) == KILN_OK,
              "Kiln hooks a function that starts with a foreign jmp");
        check(reinterpret_cast<int (*)(int)>(f)(41) == 42 && take_order() == "KF", "both run: Kiln, then the other engine, then the original once");
        check(log_has("hooks: t/fb (test) chained over " + exe_name_lower()) || log_has("hooks: t/fb (test) chained over hooks_v2_test.exe"),
              "kiln.log: \"<label> (<owner>) chained over <module>+0x...\" (the hook and its owner, GitHub issue 39)");
        const auto ch = chain::chain_of(reinterpret_cast<uintptr_t>(f));
        check(ch.size() == 1, "one link on the target");
        bool found = false;
        for (const auto& ti : chain::targets())
            if (ti.address == reinterpret_cast<uintptr_t>(f)) {
                found = ti.has_before && lower(ti.before.module) == exe_name_lower() && !ti.before.own && ti.links.size() == 1 &&
                        ti.links[0].kind == chain::Kind::Raw && ti.links[0].label == "t/fb" && !ti.has_over;
            }
        check(found, "targets(): the snapshot carries the links and the foreign hook it was chained over");
    }
    // over: Kiln hooks first, then another engine hooks over it (its decoder relocates Kiln's jmp)
    {
        auto* f = reinterpret_cast<uint8_t*>(&game_asm_fo);
        static int (*orig)(int) = nullptr;
        static auto fn = +[](int x) -> int { ran('K'); return orig(x); };
        const auto o = ord(0, "t/fo");
        A->raw_detour(6, reinterpret_cast<uintptr_t>(f), &o, reinterpret_cast<void*>(fn), reinterpret_cast<void**>(&orig), nullptr);
        take_order();
        check(reinterpret_cast<int (*)(int)>(f)(41) == 42 && take_order() == "K", "Kiln's hook alone");
        check(chain::check_foreign() == 0, "check_foreign: nothing hooked over yet");
        uint8_t own[16];
        std::memcpy(own, f, 16);
        foreign_hook(f, reinterpret_cast<void*>(&foreign_detour_fo), &g_fo_tramp);
        check(reinterpret_cast<int (*)(int)>(f)(41) == 42 && take_order() == "FK", "both run: the other engine, then Kiln, then the original once");
        const size_t over = chain::check_foreign();
        check(over == 1, "check_foreign: one target hooked over", std::to_string(over));
        check(log_has("hooked over Kiln's t/fo (test)"), "kiln.log: \"<module> hooked over Kiln's <label> (<owner>)\"");
        check(log_has(" [game folder] hooked over Kiln's t/fo (test)"),
              "kiln.log: the module's file follows its name (\"<module>+0x.. [game folder] hooked over\"; two DLLs can share a name)");
        KilnHooksStats st{};
        st.size = sizeof st;
        A->stats(&st);
        check(st.foreign_over == 1 && st.foreign_before == 1, "stats count foreign-before and foreign-over", "before=" + std::to_string(st.foreign_before) + " over=" + std::to_string(st.foreign_over));
        // the hook map records both and the sigdb live-differs list
        size_t len = 0;
        check(A->map_json(nullptr, 0, &len) == KILN_ERR_BUFFER_TOO_SMALL && len > 100, "map_json reports the needed length");
        std::string buf(len + 1, '\0');
        check(A->map_json(buf.data(), buf.size(), &len) == KILN_OK, "map_json fills the buffer");
        json j = json::parse(buf.data(), buf.data() + len, nullptr, false);
        check(j.is_object() && j.value("format", 0) == 1 && j["targets"].is_array(), "map: format 1 with targets");
        bool saw_before = false, saw_over = false;
        for (auto& t : j["targets"]) {
            if (!t["foreignBefore"].is_null()) {
                saw_before = true;
                check(lower(t["foreignBefore"].value("module", "")) == exe_name_lower() && !t["foreignBefore"].value("offset", "").empty(),
                      "map: foreignBefore names the foreign module and offset", t["foreignBefore"].dump());
            }
            if (!t["foreignOver"].is_null()) {
                saw_over = true;
                check(lower(t["foreignOver"].value("module", "")) == exe_name_lower(), "map: foreignOver names the module",
                      t["foreignOver"].dump());
                check(lower(t["foreignOver"].value("path", "")) == exe_name_lower(),
                      "map: foreignOver's path is relative to the game folder", t["foreignOver"].dump());
            }
            check(t.contains("rva") && t.contains("symbol") && t.contains("label") && t["links"].is_array(), "map: target has rva/symbol/label/links");
            for (auto& l : t["links"])
                if (!(l.contains("owner") && l.contains("kind") && l.contains("priority") && l.contains("label"))) check(false, "map: link fields");
        }
        check(saw_before && saw_over, "map: both foreign directions are listed");
        check(j["foreign"].is_array() && !j["foreign"].empty() && j["foreign"][0]["symbol"] == "fake/Fb" &&
                  lower(j["foreign"][0].value("module", "")) == exe_name_lower(),
              "map: sigdb's live-differs symbols appear under \"foreign\" with module attribution", j["foreign"].dump());
        // the foreign engine removes its jump: Kiln notices
        std::memcpy(f, own, 16);
        FlushInstructionCache(GetCurrentProcess(), f, 16);
        check(chain::check_foreign() == 0 && log_has("no longer hooked over"), "the foreign hook goes away: check_foreign clears the record");
    }
}

// The game's own `call` at X, Kiln's own hook at X + 5 installed first, then Kiln's hook at X: the bytes at X differ from
// the file's only by Kiln's own detour, so nothing is "chained over". The call's callee is hooked by another module,
// which the old diagnosis named as the hooker of X (ewabsgm's report: creative.dll, "an unnamed jump target").
void test_callsite_neighbour() {
    std::puts("-- Kiln's own hook next to a game call is not another module's hook");
    auto* x = reinterpret_cast<uint8_t*>(game_asm_cs_call);
    auto* next = reinterpret_cast<uint8_t*>(game_asm_cs_next);
    auto* callee = reinterpret_cast<uint8_t*>(&game_asm_cs_callee);
    check(x[0] == 0xE8 && next == x + 5 && next[0] == 0xBA, "the call site: E8 rel32 at X, `mov edx, 1` at X + 5");
    g_file[reinterpret_cast<uintptr_t>(x)] = std::vector<uint8_t>(x, x + 32);  // the exe file's bytes, before any hook
    snapshot_file(callee);
    foreign_hook(callee, reinterpret_cast<void*>(&foreign_detour_cs), &g_cs_tramp);
    static auto cb_next = +[](KilnRegisters*, void*) { ran('n'); };
    static auto cb_call = +[](KilnRegisters*, void*) { ran('c'); };
    const auto on = ord(0, "t/cs-next"), oc = ord(0, "t/cs-call");
    KilnHandle hn = 0, hc = 0;
    check(A->mid2(6, reinterpret_cast<uintptr_t>(next), &on, cb_next, nullptr, &hn) == KILN_OK, "Kiln's hook at X + 5 first");
    check(A->mid2(6, reinterpret_cast<uintptr_t>(x), &oc, cb_call, nullptr, &hc) == KILN_OK, "then Kiln's hook on the call at X");
    take_order();
    const int v = game_asm_cs(1);
    check(v == 3 && take_order() == "cFn", "both run around the callee's foreign hook", std::to_string(v));
    check(!log_has("t/cs-call (test) chained over") && !log_has("t/cs-call (test): the bytes at"),
          "kiln.log names no hook clash at X", log_line("t/cs-call (test) chained over"));
    bool clean = false;
    for (const auto& ti : chain::targets())
        if (ti.address == reinterpret_cast<uintptr_t>(x)) clean = !ti.has_before && !ti.has_over && ti.links.size() == 1;
    check(clean, "the map records no foreignBefore at X");
    A->revoke(hc);
    A->revoke(hn);
}

void test_game_destination_map() {
    std::puts("-- foreign jumps into the game's own code: live map and log");
    auto* dest = reinterpret_cast<uint8_t*>(&game_asm_game_dest);
    snapshot_file(dest);
    const uintptr_t rva = reinterpret_cast<uintptr_t>(dest) - A->image_base();
    char expected[32];
    std::snprintf(expected, sizeof expected, "0x%llx", static_cast<unsigned long long>(rva));
    static auto cb = +[](KilnRegisters*, void*) {};
    for (bool before : {true, false}) {
        auto* site = reinterpret_cast<uint8_t*>(before ? &game_asm_game_before : &game_asm_game_over);
        snapshot_file(site);
        uint8_t* trampoline = nullptr;
        if (before) foreign_hook(site, dest, &trampoline);
        const char* label = before ? "t/game-before" : "t/game-over";
        const auto order = ord(0, label);
        KilnHandle h = 0;
        check(A->mid2(6, reinterpret_cast<uintptr_t>(site), &order, cb, nullptr, &h) == KILN_OK,
              "install a hook for a game-destination map test");
        if (!before) {
            foreign_hook(site, dest, &trampoline);
            chain::check_foreign();
        }
        check(reinterpret_cast<int (*)(int)>(site)(41) == 42, "a foreign jump into game code still executes correctly");
        size_t len = 0;
        A->map_json(nullptr, 0, &len);
        std::string buf(len + 1, '\0');
        check(A->map_json(buf.data(), buf.size(), &len) == KILN_OK, "read the game-destination map through kiln.hooks");
        const json map = json::parse(buf.data(), buf.data() + len);
        bool found = false;
        for (const auto& t : map["targets"])
            if (t.value("label", "") == label) {
                const auto& d = t[before ? "foreignBefore" : "foreignOver"];
                found = d.is_object() && d.value("game", false) && d.value("module", "").empty() &&
                        d.value("offset", "") == expected;
            }
        check(found, "hooks.json preserves game=true and the real destination RVA in both directions");
        check(log_has(std::string("a jump into the game's own code at rva ") + expected),
              "kiln.log names the game's own code and the real RVA");
        A->revoke(h);
    }
}

void test_analyze() {
    std::puts("-- foreign hook attribution: a jump into a trampoline outside any module");
    // like safetyhook's mid-hook trampoline: some code, then `call [rip+slot]` to the handler in a module
    uint8_t* arena = static_cast<uint8_t*>(VirtualAlloc(nullptr, 0x1000, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE));
    uint8_t* tr = arena + 0x40;
    const uint8_t pre[] = {0x50, 0x53, 0x51, 0x52, 0x9C};  // push rax; push rbx; push rcx; push rdx; pushfq
    std::memcpy(tr, pre, sizeof pre);
    tr[5] = 0xFF, tr[6] = 0x15;
    const int32_t disp = static_cast<int32_t>((arena + 0x200) - (tr + 11));
    std::memcpy(tr + 7, &disp, 4);
    tr[11] = 0x9D, tr[12] = 0xC3;
    const uint64_t handler = reinterpret_cast<uint64_t>(&foreign_detour_fb);
    std::memcpy(arena + 0x200, &handler, 8);
    uint8_t site[16] = {};
    uint8_t* at = arena + 0x800;  // where the foreign E9 would sit
    rel_jmp(at, tr);
    std::memcpy(site, at, 16);
    const chain::Dest d = chain::analyze(reinterpret_cast<uintptr_t>(at), site);
    check(d.present && lower(d.module) == exe_name_lower() && d.address == handler,
          "an E9 into a trampoline that calls a handler through [rip+slot] is attributed to the handler's module", d.module);
    // plain cases
    uint8_t relay[16];
    abs_jmp(relay, reinterpret_cast<void*>(&foreign_detour_fb));
    uint8_t* at2 = arena + 0x900;
    std::memcpy(at2, relay, 14);
    uint8_t site2[16] = {};
    std::memcpy(site2, at2, 14);
    const chain::Dest d2 = chain::analyze(reinterpret_cast<uintptr_t>(at2), site2);
    check(d2.present && lower(d2.module) == exe_name_lower() && d2.offset != 0, "a 14-byte absolute jmp is followed to its module+offset");
    uint8_t plain[16] = {0x90, 0x90, 0x90, 0x90, 0x90};
    const chain::Dest d3 = chain::analyze(reinterpret_cast<uintptr_t>(at2), plain);
    check(!d3.present && d3.in_place, "bytes without a jump are reported as patched in place");
    VirtualFree(arena, 0, MEM_RELEASE);
}

void test_map_file_and_extension() {
    std::puts("-- hooks.json on disk, map extensions");
    static auto ext = +[](void* j, const char* phase) {
        auto& doc = *static_cast<nlohmann::ordered_json*>(j);
        doc["overlaps"] = nlohmann::ordered_json::array();
        doc["extPhase"] = phase;
    };
    kiln::hooks::add_map_extension(ext);
    kiln::hooks::boot_complete();
    std::ifstream in(g_state_dir / "hooks.json");
    std::string text((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
    json j = json::parse(text, nullptr, false);
    check(j.is_object() && j.value("phase", "") == "boot" && j.contains("overlaps") && j.value("extPhase", "") == "boot",
          "boot_complete writes state/hooks.json; extensions add their sections");
    check(log_has("map state/hooks.json"), "boot_complete logs its summary");
}

// Threads that call a function in a loop count their calls apiece. made(n): each of them made n more calls from now (at
// most kMustEnd), so all but the first of those began after whatever the test changed just before. Used instead of
// sleeping and hoping the callers ran meanwhile.
struct Callers {
    std::atomic<uint64_t> calls[4] = {};
    bool made(uint64_t n) {
        uint64_t from[4];
        for (int k = 0; k < 4; ++k) from[k] = calls[k].load();
        return until([&] {
            for (int k = 0; k < 4; ++k)
                if (calls[k].load() < from[k] + n) return false;
            return true;
        });
    }
};

void test_threads() {
    std::puts("-- 4 threads call in a loop while links are added and revoked");
    const uintptr_t t = reinterpret_cast<uintptr_t>(&game_stress);
    static std::atomic<uint64_t> hits[6];
    static uint64_t (*orig[6])(uint64_t) = {};
    // handlers per index: count, forward
    static auto h0 = +[](uint64_t x) -> uint64_t { hits[0]++; return orig[0](x); };
    static auto h1 = +[](uint64_t x) -> uint64_t { hits[1]++; return orig[1](x); };
    static auto h2 = +[](uint64_t x) -> uint64_t { hits[2]++; return orig[2](x); };
    static auto h3 = +[](uint64_t x) -> uint64_t { hits[3]++; return orig[3](x); };
    static auto h4 = +[](uint64_t x) -> uint64_t { hits[4]++; return orig[4](x); };
    static auto h5 = +[](uint64_t x) -> uint64_t { hits[5]++; return orig[5](x); };
    void* fns[6] = {reinterpret_cast<void*>(h0), reinterpret_cast<void*>(h1), reinterpret_cast<void*>(h2),
                    reinterpret_cast<void*>(h3), reinterpret_cast<void*>(h4), reinterpret_cast<void*>(h5)};
    KilnHandle hd[6] = {};
    auto add = [&](int i, int prio) {
        const auto o = ord(prio, "t/stress");
        return A->raw_detour(6, t, &o, fns[i], reinterpret_cast<void**>(&orig[i]), &hd[i]) == KILN_OK;
    };
    check(add(0, 30) && add(1, 20) && add(2, 10), "three links installed");
    g_real = 0;
    std::atomic<bool> stop{false};
    std::atomic<uint64_t> calls{0}, bad{0};
    Callers each;
    std::vector<std::thread> th;
    for (int k = 0; k < 4; ++k)
        th.emplace_back([&, k] {
            uint64_t i = static_cast<uint64_t>(k) * 1000003;
            while (!stop.load()) {
                const uint64_t r = game_stress(i);
                if (r != i * 3 + 1) ++bad;
                ++calls;
                ++each.calls[k];
                ++i;
            }
        });
    bool kept_up = true;
    auto nap = [&] { kept_up = each.made(100) && kept_up; };  // every caller goes through the chain as it is now
    static std::atomic<uint64_t> s_hits{0}, m_hits{0};
    static auto s_fn = +[](KilnHookCall2* c, void*) -> uintptr_t { s_hits++; return A->call_original2(c); };
    static auto m_fn = +[](KilnRegisters*, void*) { m_hits++; };
    KilnHandle hs = 0, hm = 0;
    nap();
    A->revoke(hd[1]);  // the middle one
    nap();
    add(3, 25);        // in front of one, behind another
    {
        const auto os = ord(22, "t/stress-s"), om = ord(18, "t/stress-m");
        A->detour2(6, t, &os, 1, s_fn, nullptr, &hs);
        A->mid2(6, t, &om, m_fn, nullptr, &hm);
    }
    nap();
    A->revoke(hs);
    nap();
    A->revoke(hd[0]);  // the head
    nap();
    add(4, 5);         // the tail
    add(5, 50);        // a new head
    nap();
    A->revoke(hd[2]);
    A->revoke(hd[5]);
    nap();
    check(kept_up && m_hits > 0 && s_hits > 0, "structured and mid links in the churn were reached", "s=" + std::to_string(s_hits.load()) + " m=" + std::to_string(m_hits.load()));
    A->revoke_owner(6);  // everything, at once
    nap();
    stop = true;
    for (auto& x : th) x.join();
    check(bad == 0, "every call returned the right value through every chain state", "bad=" + std::to_string(bad.load()));
    check(g_real == calls, "no lost calls: the real function ran once per call", std::to_string(g_real.load()) + " vs " + std::to_string(calls.load()));
    check(calls > 1000, "the loops really ran", std::to_string(calls.load()));
    uint64_t total_hits = 0;
    for (auto& x : hits) total_hits += x;
    check(total_hits > 0, "links were reached while they were live");
    check(game_stress(2) == 7, "the target still works with an empty chain");
}

// Random adds and revokes of every kind, with random priorities and constraints, while 4 threads call.
template <int N>
struct CL {
    static inline uint64_t (*orig)(uint64_t) = nullptr;
    static inline std::atomic<uint64_t> hits{0};
    static uint64_t fn(uint64_t x) {
        hits++;
        return orig(x);
    }
};
constexpr int kPool = 16;
template <int... I>
void add_chaos_raw(int pick, uintptr_t target, KilnOwner owner, const KilnHookOrder& o, KilnHandle* h, std::integer_sequence<int, I...>) {
    ((pick == I ? (void)A->raw_detour(owner, target, &o, reinterpret_cast<void*>(&CL<I>::fn), reinterpret_cast<void**>(&CL<I>::orig), h) : (void)0), ...);
}
struct Rec {
    KilnHandle h;
    KilnOwner owner;
    int tmpl;  // the CL<> template a raw link uses (its `original` variable belongs to that one link), else -1
};

void test_chaos() {
    std::puts("-- random link churn (raw, structured, mid; priorities, constraints, revoke_owner) under 4 calling threads");
    const uintptr_t t = reinterpret_cast<uintptr_t>(&game_chaos);
    static std::atomic<uint64_t> shits{0}, mhits{0};
    static auto s_fn = +[](KilnHookCall2* c, void*) -> uintptr_t { shits++; return A->call_original2(c); };
    static auto m_fn = +[](KilnRegisters*, void*) { mhits++; };
    std::atomic<bool> stop{false};
    std::atomic<uint64_t> calls{0}, bad{0};
    g_real = 0;
    std::vector<std::thread> th;
    for (int k = 0; k < 4; ++k)
        th.emplace_back([&, k] {
            uint64_t i = static_cast<uint64_t>(k) * 104729;
            while (!stop.load()) {
                if (game_chaos(i) != i * 3 + 7) ++bad;
                ++calls;
                ++i;
            }
        });
    uint32_t rng = 12345;
    auto rnd = [&](uint32_t n) { rng = rng * 1664525u + 1013904223u; return (rng >> 8) % n; };
    const char* names[] = {"service:kiln-chat.dll", "plugin:kiln-emf.dll", "emf:coolmod", "native:alpha"};
    const char* tokens[] = {"kiln.chat", "kiln.emf", "coolmod", "native:alpha", "nobody"};
    std::vector<Rec> live;
    unsigned used = 0;  // bit i: CL<i> belongs to a live link
    int adds = 0, revokes = 0;
    // A fixed number of steps of the seeded churn (no clock), and on until the churn has really run. The bound of a
    // wait that must end stops a churn that never gets there.
    constexpr int kSteps = 3000;
    const auto give_up = std::chrono::steady_clock::now() + kMustEnd;
    bool kept_up = true;
    for (int step = 0; step < kSteps || adds <= 100 || revokes <= 20 || calls.load() <= 1000; ++step) {
        if (std::chrono::steady_clock::now() > give_up) {
            kept_up = false;
            break;
        }
        const uint32_t act = rnd(10);
        if (act < 6 || live.size() < 3) {
            const KilnOwner owner = 1 + rnd(4);
            const char* before = rnd(4) == 0 ? tokens[rnd(5)] : nullptr;
            const char* after = rnd(4) == 0 ? tokens[rnd(5)] : nullptr;
            const KilnHookOrder o = ord(static_cast<int>(rnd(7)) - 3, "t/chaos", before, after);
            KilnHandle h = 0;
            uint32_t kind = rnd(3);
            int tmpl = -1;
            if (kind == 0) {
                for (int k = 0; k < kPool && tmpl < 0; ++k)
                    if (!(used & (1u << k))) tmpl = k;
                if (tmpl < 0) kind = 1;
            }
            KilnResult rc = KILN_ERR_INTERNAL;
            if (kind == 0) {
                add_chaos_raw(tmpl, t, owner, o, &h, std::make_integer_sequence<int, kPool>{});
                rc = h ? KILN_OK : KILN_ERR_INTERNAL;
                if (rc == KILN_OK) used |= 1u << tmpl;
            } else if (kind == 1) {
                rc = A->detour2(owner, t, &o, 1, s_fn, nullptr, &h);
            } else {
                rc = A->mid2(owner, t, &o, m_fn, nullptr, &h);
            }
            if (rc == KILN_OK && h) live.push_back({h, owner, kind == 0 ? tmpl : -1}), ++adds;
        } else if (act < 9) {
            const size_t i = rnd(static_cast<uint32_t>(live.size()));
            A->revoke(live[i].h);
            if (live[i].tmpl >= 0) used &= ~(1u << live[i].tmpl);
            live.erase(live.begin() + static_cast<long>(i));
            ++revokes;
        } else {
            const KilnOwner o = 1 + rnd(4);
            A->revoke_owner(o);
            for (size_t i = 0; i < live.size();)
                if (live[i].owner == o) {
                    if (live[i].tmpl >= 0) used &= ~(1u << live[i].tmpl);
                    live.erase(live.begin() + static_cast<long>(i));
                } else {
                    ++i;
                }
            ++revokes;
        }
        if (rnd(3) == 0) {  // the callers go through the chain as it is now
            const uint64_t c = calls.load();
            kept_up = until([&] { return calls.load() > c + 4; }) && kept_up;
        }
    }
    stop = true;
    for (auto& x : th) x.join();
    check(bad == 0, "every call returned the right value through every chain state", "bad=" + std::to_string(bad.load()));
    check(g_real == calls, "no lost calls: the real function ran once per call", std::to_string(g_real.load()) + " vs " + std::to_string(calls.load()));
    check(kept_up && adds > 100 && revokes > 20 && calls > 1000, "the churn really ran", "adds=" + std::to_string(adds) + " revokes=" + std::to_string(revokes) + " calls=" + std::to_string(calls.load()));
    // quiescent: priority order with no constraints, via the raw links that are left
    for (KilnOwner o = 1; o <= 4; ++o) A->revoke_owner(o);
    check(chain::chain_of(t).empty() && game_chaos(5) == 22, "revoke_owner of everything empties the chain");
    take_order();
    static uint64_t (*qo[4])(uint64_t) = {};
    static auto q0 = +[](uint64_t x) -> uint64_t { ran('0'); return qo[0](x); };
    static auto q1 = +[](uint64_t x) -> uint64_t { ran('1'); return qo[1](x); };
    static auto q2 = +[](uint64_t x) -> uint64_t { ran('2'); return qo[2](x); };
    static auto q3 = +[](uint64_t x) -> uint64_t { ran('3'); return qo[3](x); };
    void* qf[4] = {reinterpret_cast<void*>(q0), reinterpret_cast<void*>(q1), reinterpret_cast<void*>(q2), reinterpret_cast<void*>(q3)};
    const int prios[4] = {1, 5, 5, -2};
    for (int i = 0; i < 4; ++i) {
        const KilnHookOrder o = ord(prios[i], "t/chaos-q");
        A->raw_detour(5, t, &o, qf[i], reinterpret_cast<void**>(&qo[i]), nullptr);
    }
    game_chaos(1);
    check(take_order() == "1203", "after the churn a fresh chain still orders by priority, then registration");
    A->revoke_owner(5);
}

// A RawHook installed again in place reuses its `original` variable. A thread still inside the revoked link's handler
// reads the variable and jumps through the new link's continuation the moment install() writes it: before the chain is
// published. That cell must already name the link after the new one (here C): not 0 (it was, and the thread jumped to
// address 0) and not the real function (C would be skipped for that call). The window is a few hundred nanoseconds wide,
// so the test repeats it 400 times with a thread that spins on the variable and jumps at once.
void test_reinstall_shares_original() {
    constexpr int kRounds = 400;
    std::puts("-- a thread inside a revoked raw link continues through the re-installed link: no jump to 0, no link skipped");
    const uintptr_t t = reinterpret_cast<uintptr_t>(&game_late4);
    static void* volatile ao = nullptr;
    static std::atomic<int> inside{0};
    static auto ah = +[](uint64_t x) -> uint64_t {
        ran('A');
        void* old = ao;
        inside.fetch_add(1);
        while (ao == old) _mm_pause();  // until install() hands out the new continuation
        return reinterpret_cast<uint64_t (*)(uint64_t)>(ao)(x);
    };
    static uint64_t (*co)(uint64_t) = nullptr;
    static auto ch = +[](uint64_t x) -> uint64_t { ran('C'); return co(x); };
    take_order();
    inside = 0;
    const auto oc = ord(-5, "t/reinst-c"), oa = ord(5, "t/reinst-a");
    KilnHandle cur = 0;
    bool ok = A->raw_detour(6, t, &oc, reinterpret_cast<void*>(ch), reinterpret_cast<void**>(&co), nullptr) == KILN_OK;
    ok = A->raw_detour(6, t, &oa, reinterpret_cast<void*>(ah), const_cast<void**>(&ao), &cur) == KILN_OK && ok;
    std::atomic<int> finished{0}, taken{0};
    std::atomic<uint64_t> wrong{0};
    std::thread th([&] {
        for (int i = 0; i < kRounds; ++i) {
            while (taken.load() < i) _mm_pause();  // the previous round's record is taken before this one starts
            if (game_late4(10) != 34) ++wrong;
            finished.store(i + 1);
        }
    });
    auto wait_for = [](const std::atomic<int>& v, int n) {
        const auto t0 = std::chrono::steady_clock::now();
        while (v.load() < n) {
            if (std::chrono::steady_clock::now() - t0 > kMustEnd) return false;
            _mm_pause();
        }
        return true;
    };
    int skipped = 0, rounds = 0;
    for (int i = 0; i < kRounds && ok; ++i) {
        if (!wait_for(inside, i + 1)) { ok = false; break; }  // the thread is inside the current A
        A->revoke(cur);
        // a label of its own each round: a new link (the same label would revive the revoked one, and its continuation,
        // the value the thread waits to change, would stay the same)
        const std::string lab = "t/reinst-a" + std::to_string(i);
        const auto oai = ord(5, lab.c_str());
        ok = A->raw_detour(6, t, &oai, reinterpret_cast<void*>(ah), const_cast<void**>(&ao), &cur) == KILN_OK && ok;
        if (!wait_for(finished, i + 1)) { ok = false; break; }
        const std::string got = take_order();
        if (got != "AC" && ++skipped <= 3) std::printf("  round %d ran '%s'\n", i, got.c_str());
        ++rounds;
        taken.store(i + 1);
    }
    if (!ok) {  // let a stuck thread out
        taken = kRounds;
        ao = reinterpret_cast<void*>(+[](uint64_t x) -> uint64_t { return x; });
    }
    th.join();
    check(ok && rounds == kRounds, "every round installed A again while the thread was inside the old A", "rounds " + std::to_string(rounds));
    check(skipped == 0 && wrong == 0, "the thread always went on through the new link to C and the real function",
          "rounds that skipped C: " + std::to_string(skipped) + ", wrong results: " + std::to_string(wrong.load()));
    A->revoke_owner(6);
}

void test_first_install_under_load() {
    std::puts("-- the first link on a target goes in while 4 threads call it");
    std::atomic<bool> stop{false};
    std::atomic<uint64_t> calls{0}, bad{0};
    Callers each;
    std::vector<std::thread> th;
    for (int k = 0; k < 4; ++k)
        th.emplace_back([&, k] {
            uint64_t i = static_cast<uint64_t>(k) * 7919;
            while (!stop.load()) {
                if (game_late1(i) != i * 3 + 1) ++bad;
                if (game_late2(i) != i * 3 + 2) ++bad;
                if (game_late3(i) != i * 3 + 3) ++bad;
                calls += 3;
                ++each.calls[k];
                ++i;
            }
        });
    bool kept_up = true;
    // the 4 threads are calling (before the installs) and went through each new link (after it)
    auto nap = [&] { kept_up = each.made(100) && kept_up; };
    static std::atomic<uint64_t> hit1{0}, hit3{0};
    static uint64_t (*o1)(uint64_t) = nullptr;
    static auto f1 = +[](uint64_t x) -> uint64_t { hit1++; return o1(x); };
    static auto s2 = +[](KilnHookCall2* c, void*) -> uintptr_t { return A->call_original2(c); };
    static auto m3 = +[](KilnRegisters*, void*) { hit3++; };
    nap();
    const auto a = ord(0, "t/late1"), b = ord(0, "t/late2"), c = ord(0, "t/late3");
    bool ok = A->raw_detour(6, reinterpret_cast<uintptr_t>(&game_late1), &a, reinterpret_cast<void*>(f1), reinterpret_cast<void**>(&o1), nullptr) == KILN_OK;
    nap();
    ok = A->detour2(6, reinterpret_cast<uintptr_t>(&game_late2), &b, 1, s2, nullptr, nullptr) == KILN_OK && ok;
    nap();
    ok = A->mid2(6, reinterpret_cast<uintptr_t>(&game_late3), &c, m3, nullptr, nullptr) == KILN_OK && ok;
    nap();
    stop = true;
    for (auto& t : th) t.join();
    check(ok && bad == 0, "three first installs under load: every call still returned the right value", "bad=" + std::to_string(bad.load()));
    check(kept_up && hit1 > 0 && hit3 > 0 && calls > 1000, "the new links were reached afterwards", "calls=" + std::to_string(calls.load()));
    A->revoke_owner(6);
}

// A thread the scheduler stopped right after a function's first instruction sits inside the bytes the first detour
// replaces. It must resume at the same instruction in the trampoline, not in the middle of the new jump. The test parks
// threads there deliberately (a suspended thread with a crafted context), so the case does not wait for bad luck.
// The thread runs first and is stopped in its own loop: one that was created suspended goes through the system's thread
// start when it is resumed, and until that is done it is not yet at the place it was given.
std::atomic<int> g_park_loops{0};
DWORD WINAPI park_loop(LPVOID) {
    g_park_loops.fetch_add(1);
    for (;;) YieldProcessor();
}
HANDLE park_thread(const void* fn, size_t at, bool pushed_rbx, uint64_t rcx, bool zf) {
    DWORD tid = 0;
    const int before = g_park_loops.load();
    HANDLE h = CreateThread(nullptr, 0, &park_loop, nullptr, 0, &tid);
    if (!h) return nullptr;
    for (DWORD waited = 0; g_park_loops.load() == before; ++waited, Sleep(1))
        if (waited == kMustEndMs) return TerminateThread(h, 1), CloseHandle(h), nullptr;
    if (SuspendThread(h) == static_cast<DWORD>(-1)) return TerminateThread(h, 1), CloseHandle(h), nullptr;
    CONTEXT c{};
    c.ContextFlags = CONTEXT_CONTROL | CONTEXT_INTEGER;
    if (!GetThreadContext(h, &c)) return TerminateThread(h, 1), CloseHandle(h), nullptr;
    // the stack as it is just after `call fn` (rsp = 8 mod 16), then the instructions before `at` have run
    const uint64_t entry_rsp = ((c.Rsp - 0x400) & ~uint64_t{15}) + 8;
    auto* top = reinterpret_cast<uint64_t*>(entry_rsp);
    top[0] = reinterpret_cast<uint64_t>(&game_asm_park_done);
    c.Rsp = entry_rsp;
    if (pushed_rbx) {
        c.Rsp -= 8;
        *reinterpret_cast<uint64_t*>(c.Rsp) = 0;
    }
    c.Rip = reinterpret_cast<uint64_t>(fn) + at;
    c.Rcx = rcx;
    c.EFlags = static_cast<DWORD>((c.EFlags & ~0x40u) | (zf ? 0x40u : 0u));
    if (!SetThreadContext(h, &c)) return TerminateThread(h, 1), CloseHandle(h), nullptr;
    CONTEXT back{};
    back.ContextFlags = CONTEXT_CONTROL;
    if (!GetThreadContext(h, &back) || back.Rip != c.Rip) return TerminateThread(h, 1), CloseHandle(h), nullptr;
    return h;
}

void test_parked_threads() {
    std::puts("-- threads paused inside the replaced bytes are moved to the trampoline (first detour, nobody runs)");
    g_exit_thread = reinterpret_cast<void*>(GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "ExitThread"));
    const auto park = reinterpret_cast<uintptr_t>(&game_asm_park), jcc = reinterpret_cast<uintptr_t>(&game_asm_park_jcc);
    struct P {
        uintptr_t fn;
        size_t at;
        bool pushed;
        uint64_t rcx;
        bool zf;
        DWORD want;
        const char* what;
        HANDLE h = nullptr;
    } ps[] = {
        {park, 0, false, 9, false, 10, "at the function's first byte (stays: it runs the new jump into the chain)"},
        {park, 1, true, 41, false, 42, "after push rbx (offset 1, inside the jmp's rel32)"},
        {jcc, 2, false, 1, false, 2, "before the jne, jne taken (offset 2)"},
        {jcc, 4, false, 0, true, 100, "after the jne (offset 4; the trampoline has it at 8)"},
    };
    bool parked = true;
    for (P& p : ps) {
        p.h = park_thread(reinterpret_cast<void*>(p.fn), p.at, p.pushed, p.rcx, p.zf);
        parked = parked && p.h;
    }
    check(parked, "four threads parked at or inside the first bytes of two functions");
    if (!parked) {
        for (P& p : ps)
            if (p.h) TerminateThread(p.h, 1), CloseHandle(p.h);
        return;
    }
    static int (*po)(int) = nullptr;
    static int (*jo)(int) = nullptr;
    static std::atomic<int> phits{0}, jhits{0};
    static auto ph = +[](int x) -> int { phits++; return po(x); };
    static auto jh = +[](int x) -> int { jhits++; return jo(x); };
    const auto o = ord(0, "t/park");
    bool ok = A->raw_detour(6, park, &o, reinterpret_cast<void*>(ph), reinterpret_cast<void**>(&po), nullptr) == KILN_OK;
    ok = A->raw_detour(6, jcc, &o, reinterpret_cast<void*>(jh), reinterpret_cast<void**>(&jo), nullptr) == KILN_OK && ok;
    check(ok, "the first detours on both functions are in");
    bool moved = true;
    for (P& p : ps) {
        CONTEXT c{};
        c.ContextFlags = CONTEXT_CONTROL;
        const bool got = GetThreadContext(p.h, &c);
        const bool inside = got && c.Rip >= p.fn + 1 && c.Rip < p.fn + 16;
        const bool kept = p.at != 0 || (got && c.Rip == p.fn);  // a thread at the first byte is left where it is
        check(got && !inside && kept, (std::string("parked thread left the replaced bytes: ") + p.what).c_str(),
              got ? "rip " + std::to_string(c.Rip - p.fn) + " bytes from the function" : "no context");
        moved = moved && got && !inside && kept;
    }
    if (!moved) {  // resuming a thread in the middle of the jump would take the whole test down
        for (P& p : ps) TerminateThread(p.h, 1), CloseHandle(p.h);
        return;
    }
    for (P& p : ps) ResumeThread(p.h);
    for (P& p : ps) {
        DWORD code = 0xDEAD;
        const bool done = WaitForSingleObject(p.h, kMustEndMs) == WAIT_OBJECT_0 && GetExitCodeThread(p.h, &code);
        check(done && code == p.want, (std::string("it runs on from the trampoline to the right result: ") + p.what).c_str(),
              "exit code " + std::to_string(code) + ", wanted " + std::to_string(p.want));
        if (!done) TerminateThread(p.h, 1);
        CloseHandle(p.h);
    }
    const bool live = game_asm_park(7) == 8 && game_asm_park_jcc(0) == 100 && game_asm_park_jcc(5) == 6;
    // park: the thread parked at its first byte went through the detour (1) + the call here (1)
    check(live && phits == 2 && jhits == 2, "the detours are live for threads that enter the functions normally",
          "park hits " + std::to_string(phits.load()) + ", jcc hits " + std::to_string(jhits.load()));
    check(log_has("1 thread(s) were paused inside the first bytes") && log_has("2 thread(s) were paused inside the first bytes"),
          "kiln.log says how many threads were moved");
    A->revoke_owner(6);
}

// Under Wine a new thread is listed (NtGetNextThread, Toolhelp) as soon as the wineserver has made it, before its creator
// has started it at the Unix level. A first install that stopped the creator in that window and then asked the new
// thread for its context waited for an answer only the started thread can give: forever (4 hangs in ~1300 runs of this
// test under Wine 11.20 with ntsync, 2026-11-20; a thread pool thread was inside NtCreateThreadEx each time). Here two
// threads create threads nonstop while 48 first installs go in: each must finish, and nothing may break.
void test_installs_while_threads_start() {
    std::puts("-- 48 first installs while 2 other threads keep creating threads (some listed before they have started)");
    std::atomic<bool> stop{false};
    std::atomic<uint64_t> made{0};
    std::vector<std::thread> churn;
    for (int k = 0; k < 2; ++k)
        churn.emplace_back([&] {
            while (!stop.load()) {
                HANDLE h = CreateThread(nullptr, 0, [](LPVOID) -> DWORD { return 0; }, nullptr, 0, nullptr);
                if (!h) continue;
                WaitForSingleObject(h, INFINITE);
                CloseHandle(h);
                ++made;
            }
        });
    while (made.load() < 20) Sleep(1);
    static std::atomic<int> hits{0};
    static auto m = +[](KilnRegisters*, void*) { hits++; };
    const auto o = ord(0, "t/start");
    const auto first = reinterpret_cast<uintptr_t>(game_start_many);
    const size_t lines_before = log_count("hooks: detour on rva");
    int placed = 0;
    for (int i = 0; i < 48; ++i)
        placed += A->mid2(6, first + 32 * static_cast<uintptr_t>(i), &o, m, nullptr, nullptr) == KILN_OK;
    stop = true;
    for (auto& t : churn) t.join();
    check(placed == 48, "48 first installs while threads were being created: each finished and was placed",
          "placed " + std::to_string(placed) + ", threads created meanwhile " + std::to_string(made.load()));
    bool right = true;
    for (int i = 0; i < 48; ++i)
        right = right && reinterpret_cast<int (*)(int)>(first + 32 * static_cast<uintptr_t>(i))(i) == i + 1;
    check(right && hits == 48, "every function still returns x + 1 and runs its mid link once",
          "hits " + std::to_string(hits.load()));
    check(log_count("hooks: detour on rva") >= lines_before + 48, "each install logged its stop");
    size_t with_unstarted = 0;  // Wine only (Windows makes a thread and its TEB at once): not asserted
    {
        std::lock_guard lock(g_log_mutex);
        for (const auto& l : g_lines)
            if (l.find("hooks: detour on rva") != std::string::npos && l.find(" 0 not started yet") == std::string::npos &&
                l.find("not started yet") != std::string::npos)
                ++with_unstarted;
    }
    std::printf("  info: %zu of the installs stopped a thread that had not started yet\n", with_unstarted);
    A->revoke_owner(6);
}

// The first install stops every other thread of the process. Many of them (the game has dozens): all must come back.
void test_many_threads_stopped() {
    std::puts("-- a first install with 64 other threads alive stops them, writes the jump and resumes every one");
    HANDLE go = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    std::vector<HANDLE> th;
    static std::atomic<int> started{0};
    started = 0;
    for (int i = 0; i < 64; ++i)
        th.push_back(CreateThread(
            nullptr, 0,
            [](LPVOID ev) -> DWORD {
                ++started;
                return WaitForSingleObject(static_cast<HANDLE>(ev), kMustEndMs) == WAIT_OBJECT_0 ? 7 : 1;
            },
            go, 0, nullptr));
    // every thread runs its own code (it is past its start), its next step the wait
    check(until([] { return started.load() == 64; }), "64 threads started and are at their wait");
    static int (*io)(int) = nullptr;
    static int (*io2)(int) = nullptr;
    static auto ih = +[](int x) -> int { return io(x); };
    static auto ih2 = +[](int x) -> int { return io2(x); };
    const auto o = ord(0, "t/idle");
    const size_t lines_before = log_count("hooks: detour on rva");
    // two first installs in a row: each lists, stops and resumes all threads again
    bool ok = A->raw_detour(6, reinterpret_cast<uintptr_t>(&game_asm_idle), &o, reinterpret_cast<void*>(ih),
                            reinterpret_cast<void**>(&io), nullptr) == KILN_OK;
    ok = A->raw_detour(6, reinterpret_cast<uintptr_t>(&game_asm_idle2), &o, reinterpret_cast<void*>(ih2),
                       reinterpret_cast<void**>(&io2), nullptr) == KILN_OK && ok;
    SetEvent(go);
    bool all = true;
    for (HANDLE h : th) {
        DWORD code = 0;
        all = all && WaitForSingleObject(h, kMustEndMs) == WAIT_OBJECT_0 && GetExitCodeThread(h, &code) && code == 7;
        CloseHandle(h);
    }
    CloseHandle(go);
    check(ok && game_asm_idle(1) == 2 && game_asm_idle2(1) == 2, "the detours are in and work");
    check(all, "all 64 threads were resumed (none left stopped)");
    check(log_count("hooks: detour on rva") == lines_before + 2, "kiln.log reports each stop");
    size_t least = SIZE_MAX;
    {
        std::lock_guard lock(g_log_mutex);
        int shown = 0;
        for (auto it = g_lines.rbegin(); it != g_lines.rend() && shown < 2; ++it)
            if (const size_t at = it->find("hooks: detour on rva"); at != std::string::npos) {
                std::printf("  info: %s\n", it->c_str());
                const size_t w = it->find(" written with ", at);
                least = std::min<size_t>(least, w == std::string::npos ? 0 : std::strtoull(it->c_str() + w + 14, nullptr, 10));
                ++shown;
            }
    }
    check(least >= 64, "each install stopped the 64 waiting threads (and more)", "least " + std::to_string(least));
    check(log_count("could not be opened or stopped") == 0, "no thread failed to open or stop (the count is of stopped threads)");
    A->revoke_owner(6);
}

// ---- the client header
const KilnHooksApi* g_fake_table = nullptr;
const void* KILN_CALL fake_service(KilnStr name, uint32_t min_version) {
    if (kiln::sv(name) != "kiln.hooks") return nullptr;
    return g_fake_table && g_fake_table->header.version >= min_version ? g_fake_table : nullptr;
}
kiln::RawHook g_hdr;
kiln::RawHook g_hdr_moved;
uintptr_t g_hdr_caller = 0;
uint64_t hdr_fn(uint64_t a, int b) {
    g_hdr_caller = g_hdr.caller();
    ran('H');
    return g_hdr.call<uint64_t>(a + 1, b);
}
struct SameLayoutCtx {  // a safetyhook::Context stand-in: same size and field order
    KilnRegisters r;
};
void hdr_mid(SameLayoutCtx& c) {
    ran('m');
    c.r.rcx += 5;
}

void test_client_header() {
    std::puts("-- kiln_hook.hpp: RawHook and MidHook2 against the v2 table");
    KilnApi api{};
    api.size = sizeof api;
    api.abi_version = KILN_ABI_VERSION;
    api.service = &fake_service;
    g_fake_table = A;
    const uintptr_t t = reinterpret_cast<uintptr_t>(&game_hdr);
    check(g_hdr.install(&api, 6, t, reinterpret_cast<void*>(&hdr_fn), "hdr/game_hdr", 3) && g_hdr && g_hdr.handle(), "RawHook::install in place");
    take_order();
    g_probe = false;
    volatile uint64_t av = 4;
    volatile int bv = 2;
    const uint64_t r = game_hdr(av, bv);
    check(r == 5 * 10 + 2 && take_order() == "H", "call<R>(args...) continues the chain and the real function");
    check(g_hdr_caller != 0, "caller() inside the handler is the game's call site (non-zero)");
    check(g_hdr.original<uint64_t (*)(uint64_t, int)>() != nullptr, "original<T>() gives the continuation");
    kiln::MidHook2 mh = kiln::MidHook2::create(&api, 6, t, &hdr_mid, "hdr/mid", 0);
    check(static_cast<bool>(mh), "MidHook2::create takes a handler of any same-layout context type");
    take_order();
    const uint64_t r2 = game_hdr(av, bv);  // mid (prio 0) after the raw link (prio 3): rcx 4 -> raw +1 -> mid +5 = 10 -> 102
    check(r2 == (4 + 1 + 5) * 10 + 2 && take_order() == "Hm", "raw link then mid link on one target through the header", std::to_string(r2));
    mh.revoke();
    check(!mh && take_order().empty(), "MidHook2::revoke");
    g_hdr_moved = std::move(g_hdr);
    check(g_hdr_moved && !g_hdr, "RawHook moves");
    g_hdr_moved.revoke();
    check(!g_hdr_moved, "RawHook::revoke");
    uint64_t (*stale)(uint64_t, int) = nullptr;
    (void)stale;
    take_order();
    check(game_hdr(av, bv) == 4 * 10 + 2 && take_order().empty(), "after revoke the chain is empty again");
    // re-installing / assigning replaces the link instead of stacking a second one (safetyhook's assignment semantics)
    check(g_hdr.install(&api, 6, t, reinterpret_cast<void*>(&hdr_fn), "hdr/game_hdr", 3), "RawHook::install again");
    const KilnHandle first = g_hdr.handle();
    check(g_hdr.install(&api, 6, t, reinterpret_cast<void*>(&hdr_fn), "hdr/game_hdr", 3) && g_hdr.handle() != first,
          "RawHook::install on a live hook");
    take_order();
    check(game_hdr(av, bv) == 5 * 10 + 2 && take_order() == "H" && chain::chain_of(t).size() == 1,
          "install() on a live hook replaced the link (one link, the handler runs once)");
    g_hdr = kiln::RawHook::create(&api, 6, t, reinterpret_cast<void*>(&hdr_fn), "hdr/game_hdr", 3);
    take_order();
    check(g_hdr && game_hdr(av, bv) == 5 * 10 + 2 && take_order() == "H" && chain::chain_of(t).size() == 1,
          "g = RawHook::create(...) over a live hook revokes the old link");
    g_hdr = {};
    take_order();
    check(!g_hdr && g_hdr.original<uint64_t (*)(uint64_t, int)>() != nullptr && chain::chain_of(t).empty() &&
              game_hdr(av, bv) == 4 * 10 + 2 && take_order().empty(),
          "g = {} revokes the link and keeps original() valid for a handler still running");
    kiln::MidHook2 m1 = kiln::MidHook2::create(&api, 6, t, &hdr_mid, "hdr/mid", 0);
    m1 = kiln::MidHook2::create(&api, 6, t, &hdr_mid, "hdr/mid", 0);
    check(m1 && chain::chain_of(t).size() == 1, "MidHook2 assignment revokes the old link");
    m1 = {};
    check(!m1 && chain::chain_of(t).empty(), "MidHook2 = {} revokes");
    // a core that only has v1
    KilnHooksApi v1 = *A;
    v1.header.version = 1;
    v1.header.size = offsetof(KilnHooksApi, raw_detour);
    g_fake_table = &v1;
    kiln::RawHook none;
    check(!none.install(&api, 6, t, reinterpret_cast<void*>(&hdr_fn), "x") && !none && none.error() != nullptr,
          "a v1-only kiln.hooks makes install() fail with an error text", none.error() ? none.error() : "");
    g_fake_table = A;
}

void test_thread_tables() {
    std::puts("-- per-thread caller tables are recycled");
    const size_t before = chain::thread_tables();
    for (int round = 0; round < 3; ++round) {
        std::vector<std::thread> th;
        for (int k = 0; k < 8; ++k) th.emplace_back([] { game_stress(1); });
        for (auto& t : th) t.join();
    }
    const size_t after = chain::thread_tables();
    check(after <= before + 8 + 2, "24 short-lived threads reuse the tables of finished ones", "before=" + std::to_string(before) + " after=" + std::to_string(after));
    // a thread's first hooked call (table lookup, recycling: OpenThread on finished threads) keeps its last-error value
    DWORD err = 0;
    std::thread([&] {
        SetLastError(0xBEEF);
        game_stress(1);
        err = GetLastError();
    }).join();
    check(err == 0xBEEF, "the first hooked call of a thread preserves GetLastError()", std::to_string(err));
}


// ---- finding 1: mid links keep safetyhook's trampoline_rsp contract (v1 mid and mid2)
std::atomic<int> g_er_mode{0};  // 0 = leave alone, 1 = early return (rax = 777, trampoline_rsp = rsp), 2 = rip -> alt
std::atomic<int> g_er_hits{0};
void KILN_CALL er_cb(KilnRegisters* r, void*) {
    ++g_er_hits;
    const int m = g_er_mode.load();
    if (m == 1) {
        r->rax = 777;
        r->trampoline_rsp = r->rsp;  // safetyhook's rule: the top of that stack is where execution resumes
    } else if (m == 2) {
        r->rip = reinterpret_cast<uintptr_t>(&game_asm_alt);
    }
}

void test_mid_entry_semantics() {
    std::puts("-- mid links at a function entry: early return with trampoline_rsp = rsp, rip redirect, no change (v1 mid, mid2)");
    KilnRegisters probe{};
    check(reinterpret_cast<uint8_t*>(&probe.trampoline_rsp) - reinterpret_cast<uint8_t*>(&probe) == 0x188 &&
              reinterpret_cast<uint8_t*>(&probe.rip) - reinterpret_cast<uint8_t*>(&probe) == 0x190,
          "KilnRegisters keeps Context64's offsets");
    KilnHandle h1 = 0, h2 = 0;
    check(A->mid(6, reinterpret_cast<uintptr_t>(&game_asm_er1), 0, er_cb, nullptr, &h1) == KILN_OK, "v1 mid at an entry");
    const auto o = ord(0, "t/er2");
    check(A->mid2(6, reinterpret_cast<uintptr_t>(&game_asm_er2), &o, er_cb, nullptr, &h2) == KILN_OK, "mid2 at an entry");
    struct {
        int (*fn)(int);
        const char* api;
    } cases[] = {{&game_asm_er1, "v1 mid"}, {&game_asm_er2, "mid2"}};
    for (auto& c : cases) {
        void* f = reinterpret_cast<void*>(c.fn);
        g_er_hits = 0;
        g_er_mode = 0;
        const int a = kiln_check_call(f, 41);
        g_er_mode = 1;
        const int b = kiln_check_call(f, 41);
        g_er_mode = 2;
        const int d = kiln_check_call(f, 41);
        g_er_mode = 0;
        // the same from a fresh thread (its first hooked call takes the slow path)
        int e = 0;
        g_er_mode = 1;
        std::thread([&] { e = kiln_check_call(f, 5); }).join();
        g_er_mode = 0;
        check(a == 42, (std::string(c.api) + ": a handler that changes nothing: the function runs, the stack is intact").c_str(),
              std::to_string(a));
        check(b == 777, (std::string(c.api) + ": early return (rax = 777, trampoline_rsp = rsp) returns to the caller with its stack").c_str(),
              std::to_string(b));
        check(d == 1041, (std::string(c.api) + ": rip redirected to another function at the entry").c_str(), std::to_string(d));
        check(e == 777 && g_er_hits == 4, (std::string(c.api) + ": early return on a thread's first hooked call").c_str(),
              std::to_string(e));
    }
    // in a chain: a mid link that changes nothing, then one that returns early; the raw link after them never runs
    static std::atomic<int> plain{0}, raw_after{0};
    static int (*o3)(int) = nullptr;
    static auto plain_cb = +[](KilnRegisters*, void*) { ++plain; };
    static auto raw3 = +[](int x) -> int { ++raw_after; return o3(x); };
    const auto op = ord(10, "t/er3-plain"), oe = ord(5, "t/er3-early"), orr = ord(0, "t/er3-raw");
    bool ok = A->mid2(6, reinterpret_cast<uintptr_t>(&game_asm_er3), &op, plain_cb, nullptr, nullptr) == KILN_OK;
    ok = A->mid2(6, reinterpret_cast<uintptr_t>(&game_asm_er3), &oe, er_cb, nullptr, nullptr) == KILN_OK && ok;
    ok = A->raw_detour(6, reinterpret_cast<uintptr_t>(&game_asm_er3), &orr, reinterpret_cast<void*>(raw3),
                       reinterpret_cast<void**>(&o3), nullptr) == KILN_OK && ok;
    g_er_mode = 1;
    const int r = kiln_check_call(reinterpret_cast<void*>(&game_asm_er3), 1);
    g_er_mode = 0;
    const int r2 = kiln_check_call(reinterpret_cast<void*>(&game_asm_er3), 1);
    check(ok && r == 777 && plain == 2 && raw_after == 1 && r2 == 2,
          "mid, early-return mid, raw on one target: the early return skips the rest of the chain, stack intact",
          std::to_string(r) + "/" + std::to_string(r2));
    A->revoke_owner(6);
}

// ---- findings 3 and 8: RawHook re-installed on a live hook while threads call it
kiln::RawHook g_rr;
thread_local int t_rr_depth = 0;
std::atomic<int> g_rr_max{0};
std::atomic<uint64_t> g_rr_runs{0};
uint64_t rr_fn(uint64_t x) {
    const int d = ++t_rr_depth;
    int m = g_rr_max.load();
    while (d > m && !g_rr_max.compare_exchange_weak(m, d)) {}
    g_rr_runs.fetch_add(1);
    uint64_t r = 0xDEAD;
    if (d < 64) r = g_rr.call<uint64_t>(x);  // stop long before the stack overflows: the check below fails instead
    --t_rr_depth;
    return r;
}

void test_reinstall_live(int mode) {
    static const char* names[] = {"priority raised on each re-install", "same priority", "g = RawHook::create(...) with raised priority",
                                  "a new label each time, raised priority"};
    std::printf("-- RawHook re-installed on a live hook 300 times while 4 threads call it: %s\n", names[mode]);
    KilnApi api{};
    api.size = sizeof api;
    api.abi_version = KILN_ABI_VERSION;
    api.service = &fake_service;
    g_fake_table = A;
    const uintptr_t t = reinterpret_cast<uintptr_t>(&game_rr);
    static uint64_t (*other_o)(uint64_t) = nullptr;  // another link after it: must run exactly once per call too
    static std::atomic<uint64_t> other_runs{0};
    static auto other = +[](uint64_t x) -> uint64_t { ++other_runs; return other_o(x); };
    const auto oo = ord(-100, "t/rr-other");
    bool ok = A->raw_detour(5, t, &oo, reinterpret_cast<void*>(other), reinterpret_cast<void**>(&other_o), nullptr) == KILN_OK;
    ok = g_rr.install(&api, 6, t, reinterpret_cast<void*>(&rr_fn), "t/rr", 0) && ok;
    g_rr_max = 0;
    g_rr_runs = 0;
    other_runs = 0;
    std::atomic<bool> stop{false};
    std::atomic<uint64_t> wrong{0}, calls{0};
    const uint64_t real0 = g_real.load();
    std::vector<std::thread> th;
    for (int i = 0; i < 4; ++i)
        th.emplace_back([&] {
            volatile uint64_t v = 10;
            while (!stop.load(std::memory_order_relaxed)) {
                if (game_rr(v) != 35) wrong.fetch_add(1);
                calls.fetch_add(1);
            }
        });
    for (int i = 1; i <= 300 && ok; ++i) {
        const int prio = mode == 1 ? 0 : i;
        if (mode == 2) {
            g_rr = kiln::RawHook::create(&api, 6, t, reinterpret_cast<void*>(&rr_fn), "t/rr", prio);
            ok = static_cast<bool>(g_rr);
        } else if (mode == 3) {
            const std::string lab = "t/rr-" + std::to_string(i);
            ok = g_rr.install(&api, 6, t, reinterpret_cast<void*>(&rr_fn), lab.c_str(), prio);
        } else {
            ok = g_rr.install(&api, 6, t, reinterpret_cast<void*>(&rr_fn), "t/rr", prio);
        }
        if (i % 50 == 0) {  // the callers go through the chain as it is now
            const uint64_t c = calls.load();
            ok = until([&] { return calls.load() > c + 4; }) && ok;
        }
    }
    stop = true;
    for (auto& x : th) x.join();
    const uint64_t n = calls.load(), real = g_real.load() - real0;
    check(ok && chain::chain_of(t).size() == 2, "every re-install succeeded; one link of the handler is left");
    check(g_rr_max == 1, "the handler never ran nested (no recursion through the shared original)",
          "deepest nesting " + std::to_string(g_rr_max.load()));
    check(wrong == 0 && g_rr_runs == n && other_runs == n && real == n,
          "each call ran the handler once, the link after it once and the real function once",
          "calls " + std::to_string(n) + ", handler " + std::to_string(g_rr_runs.load()) + ", other " +
              std::to_string(other_runs.load()) + ", real " + std::to_string(real) + ", wrong " + std::to_string(wrong.load()));
    g_rr.revoke();
    A->revoke_owner(5);
    A->revoke_owner(6);
}

// ---- finding 4: revoked links leave the chain order and an identical re-install takes the old slot again
void test_revival() {
    std::puts("-- revival: the same handler installed again after a revoke takes its old link slot");
    const uintptr_t t = reinterpret_cast<uintptr_t>(&game_rv);
    static std::atomic<int> sruns{0};
    static auto sfn = +[](KilnHookCall2* c, void*) -> uintptr_t { ++sruns; return A->call_original2(c); };
    static int tag = 0;
    const auto o = ord(0, "t/rev-s");
    KilnHandle h1 = 0, h2 = 0, h3 = 0;
    A->detour2(6, t, &o, 1, sfn, &tag, &h1);
    const size_t n0 = chain::link_count();
    check(A->revoke(h1) == KILN_OK && A->detour2(6, t, &o, 1, sfn, &tag, &h2) == KILN_OK, "structured: revoke, install again");
    check(chain::link_count() == n0 && h2 != h1, "...it took the same slot with a new handle", std::to_string(chain::link_count() - n0));
    check(A->revoke(h1) == KILN_ERR_NOT_FOUND && chain::chain_of(t).size() == 1, "the old handle no longer revokes it");
    sruns = 0;
    check(game_rv(1) == 9 && sruns == 1, "the revived link runs");
    const auto o2 = ord(0, "t/rev-s2");
    A->detour2(6, t, &o2, 1, sfn, &tag, &h3);
    check(chain::link_count() == n0 + 1, "another label is another link");
    A->revoke(h2);
    A->revoke(h3);
    for (int i = 0; i < 50; ++i) {  // a service that toggles its hook
        KilnHandle h = 0;
        A->detour2(6, t, &o, 1, sfn, &tag, &h);
        A->revoke(h);
    }
    check(chain::link_count() == n0 + 1, "50 install/revoke rounds of one handler take no new slot");
    // raw: a thread inside the old incarnation's handler finishes correctly after the revival
    static uint64_t (*ro)(uint64_t) = nullptr;
    static std::atomic<int> rruns{0}, inside{0};
    static std::atomic<bool> hold{false};
    static auto rfn = +[](uint64_t x) -> uint64_t {
        ++rruns;
        if (hold.load()) {
            ++inside;
            while (hold.load()) _mm_pause();
        }
        return ro(x);
    };
    const auto orw = ord(0, "t/rev-raw");
    KilnHandle r1 = 0, r2 = 0;
    A->raw_detour(6, t, &orw, reinterpret_cast<void*>(rfn), reinterpret_cast<void**>(&ro), &r1);
    const size_t n1 = chain::link_count();
    void* const cont1 = reinterpret_cast<void*>(ro);
    rruns = 0;
    g_real = 0;
    hold = true;
    uint64_t got = 0;
    std::thread th([&] { got = game_rv(2); });
    if (!until([] { return inside.load() != 0; })) hold = false;  // the check below fails
    A->revoke(r1);
    A->raw_detour(6, t, &orw, reinterpret_cast<void*>(rfn), reinterpret_cast<void**>(&ro), &r2);
    hold = false;
    th.join();
    check(chain::link_count() == n1 && reinterpret_cast<void*>(ro) == cont1, "raw: revived in its slot, the same continuation");
    check(got == 12 && rruns == 1 && g_real == 1, "a call inside the old incarnation goes on once to the real function",
          std::to_string(got) + " runs " + std::to_string(rruns.load()));
    rruns = 0;
    check(game_rv(2) == 12 && rruns == 1, "a new call runs the revived link once");
    // the map and stats walk live links only
    size_t live_rows = 0;
    for (const auto& ti : chain::targets())
        if (ti.address == t) live_rows = ti.links.size();
    check(live_rows == 1, "targets(): only the live link is listed", std::to_string(live_rows));
    KilnHooksStats st{};
    st.size = sizeof st;
    const KilnResult src = A->stats(&st);
    check(src == KILN_OK && st.links_used == chain::link_count() && st.links_cap == chain::kMaxLinks,
          "stats: links_used / links_cap", std::to_string(st.links_used) + "/" + std::to_string(st.links_cap));
    struct V2Stats {  // dev.21's first v2 layout (without links_used/links_cap)
        uint32_t size, a, b, c, d;
        uint64_t e, f;
        uint32_t raw_links, fb, fo, targets;
    } old{};
    old.size = sizeof old;
    check(A->stats(reinterpret_cast<KilnHooksStats*>(&old)) == KILN_OK && old.targets == st.targets && old.raw_links == st.raw_links,
          "stats: the earlier v2 size still gets its v2 fields");
    A->revoke_owner(6);
}

// ---- finding 2: the map writer never throws
void test_map_robust() {
    std::puts("-- the hook map: an invalid UTF-8 label and a throwing extension");
    static uint64_t (*o)(uint64_t) = nullptr;
    static auto fn = +[](uint64_t x) -> uint64_t { return o(x); };
    const auto bad = ord(0, "t/bad\xff\xfe label");
    check(A->raw_detour(6, reinterpret_cast<uintptr_t>(&game_ord3), &bad, reinterpret_cast<void*>(fn), reinterpret_cast<void**>(&o),
                        nullptr) == KILN_OK, "a link with an invalid UTF-8 label");
    static auto thrower = +[](void* j, const char*) {
        auto& doc = *static_cast<nlohmann::ordered_json*>(j);
        nlohmann::ordered_json x = 5;
        x.push_back(1);  // json type_error
        doc["never"] = x;
    };
    kiln::hooks::add_map_extension(thrower);
    bool all = true;
    for (int i = 0; i < 2; ++i) {
        size_t len = 0;
        A->map_json(nullptr, 0, &len);
        std::string buf(len + 1, '\0');
        const KilnResult rc = A->map_json(buf.data(), buf.size(), &len);
        json j = json::parse(buf.data(), buf.data() + len, nullptr, false);
        bool label = false;
        if (j.is_object())
            for (auto& t : j["targets"])
                for (auto& l : t["links"]) label = label || l.value("label", "").rfind("t/bad", 0) == 0;
        all = all && rc == KILN_OK && j.is_object() && j.contains("overlaps") && !j.contains("never") && label &&
              j["linkSlots"].value("cap", 0) == 65536 && j["linkSlots"].value("used", 0) > 0;
    }
    check(all, "map_json works twice: the label is replaced, the other extensions' sections stay, linkSlots is there");
    check(log_count("hook-map extension failed") == 1, "the failing extension is logged once");
    // The map timer (armed by every change since boot) may write the file too, at any moment: look at what this call
    // wrote, not at what the file holds when it is read.
    size_t writes_before = 0;
    {
        std::lock_guard lock(g_map_writes_mutex);
        writes_before = g_map_writes.size();
    }
    kiln::hooks::write_map("test");
    bool written = false;
    {
        std::lock_guard lock(g_map_writes_mutex);
        for (size_t i = writes_before; i < g_map_writes.size(); ++i) {
            const json w = json::parse(g_map_writes[i], nullptr, false);
            written = written || (w.is_object() && w.value("phase", "") == "test");
        }
    }
    check(written, "hooks.json is still written");
    A->revoke_owner(6);
}

// ---- finding 5: a refused address costs no stub memory and no new log line
void test_refused_target() {
    std::puts("-- a target whose first detour is refused: refused again at once, retried when its bytes change");
    static int (*o)(int) = nullptr;
    static auto fn = +[](int x) -> int { return o(x) + 100; };
    const auto ob = ord(0, "t/bad-bytes");
    const uintptr_t t = reinterpret_cast<uintptr_t>(&game_asm_bad[0]);
    const size_t c0 = chain::code_bytes_used(), l0 = log_count("could not detour");
    const KilnResult r1 = A->raw_detour(6, t, &ob, reinterpret_cast<void*>(fn), reinterpret_cast<void**>(&o), nullptr);
    const size_t c1 = chain::code_bytes_used();
    const KilnResult r2 = A->raw_detour(6, t, &ob, reinterpret_cast<void*>(fn), reinterpret_cast<void**>(&o), nullptr);
    const KilnResult r3 = A->raw_detour(6, t, &ob, reinterpret_cast<void*>(fn), reinterpret_cast<void**>(&o), nullptr);
    check(r1 == KILN_ERR_UNAVAILABLE && log_count("could not detour") == l0 + 1, "the first attempt fails and is logged",
          std::to_string(r1));
    check(r2 == KILN_ERR_UNAVAILABLE && r3 == KILN_ERR_UNAVAILABLE && chain::code_bytes_used() == c1 &&
              log_count("could not detour") == l0 + 1,
          "the next attempts are refused at once: no stub memory, no new line", std::to_string(c1 - c0) + " bytes once");
    const uint8_t good[] = {0x53, 0x48, 0x83, 0xEC, 0x20, 0x89, 0xC8, 0x83, 0xC0, 0x01, 0x48, 0x83, 0xC4, 0x20, 0x5B, 0xC3};
    DWORD old = 0;
    VirtualProtect(game_asm_bad, sizeof good, PAGE_EXECUTE_READWRITE, &old);
    std::memcpy(game_asm_bad, good, sizeof good);
    VirtualProtect(game_asm_bad, sizeof good, old, &old);
    FlushInstructionCache(GetCurrentProcess(), game_asm_bad, sizeof good);
    const KilnResult r4 = A->raw_detour(6, t, &ob, reinterpret_cast<void*>(fn), reinterpret_cast<void**>(&o), nullptr);
    check(r4 == KILN_OK && reinterpret_cast<int (*)(int)>(t)(1) == 102,
          "after the bytes changed it is tried again and works", std::to_string(r4));
    check(chain::code_bytes_used() == c1 + 48, "the failed target's entry stub was used again (only the link's stub is new)",
          std::to_string(chain::code_bytes_used() - c1));
    A->revoke_owner(6);
}

// ---- findings 7 and 10: the map does not look symbols up again; mid calls are counted per thread
void test_symbol_cache_and_counts() {
    std::puts("-- the map reuses each target's symbol name; dispatch counts stay per thread");
    size_t len = 0;
    A->map_json(nullptr, 0, &len);
    const int a = kiln::sigdb::g_sym_calls.load();
    A->map_json(nullptr, 0, &len);
    A->map_json(nullptr, 0, &len);
    const int b = kiln::sigdb::g_sym_calls.load();
    chain::refresh_symbols();
    A->map_json(nullptr, 0, &len);
    const int c = kiln::sigdb::g_sym_calls.load();
    check(b == a && c > b, "two map builds look up no symbol; after refresh_symbols() each target is asked once",
          std::to_string(b - a) + ", then " + std::to_string(c - b));
    static auto m = +[](KilnRegisters*, void*) {};
    const auto o = ord(0, "t/count");
    A->mid2(6, reinterpret_cast<uintptr_t>(&game_asm_mid), &o, m, nullptr, nullptr);
    KilnHooksStats s0{}, s1{};
    s0.size = s1.size = sizeof s0;
    A->stats(&s0);
    std::vector<std::thread> th;
    for (int k = 0; k < 4; ++k)
        th.emplace_back([] {
            for (int i = 0; i < 1000; ++i) game_asm_mid(i);
        });
    for (auto& x : th) x.join();
    A->stats(&s1);
    check(s1.mid_calls - s0.mid_calls == 4000, "stats mid_calls sums the threads' own counts",
          std::to_string(s1.mid_calls - s0.mid_calls));
    A->revoke_owner(6);
}

// ---- hooks inside another module (open_module, 0.2.0-dev.29.19): XHL-Creative-Mode-Fix's mid hook in creative.dll
struct HooksModuleInfo {
    void* add;
    void* add_mid;
    void* twice;
    void* marked;
    const void* data;
};

std::wstring exe_dir() {
    wchar_t path[MAX_PATH];
    const DWORD n = GetModuleFileNameW(nullptr, path, MAX_PATH);
    std::wstring w(path, n);
    return w.substr(0, w.find_last_of(L"\\/") + 1);
}

KilnStr kstr(const char* s) { return KilnStr{s, std::strlen(s)}; }

void test_foreign_module() {
    std::puts("-- hooks inside another module: refused until the module is opened; then pinned, hooked, named, scanned");
    const HMODULE dll = LoadLibraryW((exe_dir() + L"hooks-v2-module.dll").c_str());
    check(dll != nullptr, "hooks-v2-module.dll loads (another mod's DLL)");
    if (!dll) return;
    HooksModuleInfo mi{};
    const auto info = reinterpret_cast<void (*)(HooksModuleInfo*)>(reinterpret_cast<void*>(GetProcAddress(dll, "hooks_module_info")));
    if (info) info(&mi);
    check(info && mi.add && mi.add_mid && mi.marked && mi.data, "it hands out its functions");
    if (!info) return;
    const auto mod_add = reinterpret_cast<int (*)(int)>(mi.add);
    const auto mod_twice = reinterpret_cast<int (*)(int)>(mi.twice);
    const uintptr_t mid_at = reinterpret_cast<uintptr_t>(mi.add_mid);
    static auto plus100 = +[](KilnRegisters* r, void*) { r->rcx += 100; ran('X'); };
    const auto om = ord(0, "t/module-mid");
    // what netjunk's kiln.log showed: "Hooks.Mid(0x7FFB83A7F5F7): invalid argument" for an address in creative.dll
    check(A->mid2(6, mid_at, &om, plus100, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT &&
              A->mid(6, mid_at, 0, plus100, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT,
          "an address in a module nobody opened is still refused (the game's image only)");
    const bool has = A->header.size >= offsetof(KilnHooksApi, module_scan) + sizeof(void*) && A->open_module && A->module_scan;
    check(has && offsetof(KilnHooksApi, open_module) == 312 && offsetof(KilnHooksApi, module_scan) == 320 && A->header.size >= 328,
          "the table carries open_module at 312 and module_scan at 320 (328 bytes and more: write_owned and read_owned follow "
          "since 0.2.0-dev.32)", "size " + std::to_string(A->header.size));
    if (!has) return;
    KilnHooksModule m{};
    m.size = sizeof m;
    check(A->open_module(6, kstr("hooks-v2-never-loaded.dll"), &m) == KILN_ERR_NOT_FOUND &&
              GetModuleHandleW(L"hooks-v2-never-loaded.dll") == nullptr,
          "a module that is not loaded: not found, and open_module does not load it");
    check(A->open_module(6, kstr(""), &m) == KILN_ERR_INVALID_ARGUMENT, "an empty name is refused");
    KilnHooksModule small{};
    small.size = 8;
    check(A->open_module(6, kstr("hooks-v2-module.dll"), &small) == KILN_ERR_INVALID_ARGUMENT, "a short out struct is refused");
    // one of Kiln's own modules (a copy of the test DLL under a kiln-*.dll name)
    const std::wstring own = exe_dir() + L"kiln-hooks-v2-own.dll";
    CopyFileW((exe_dir() + L"hooks-v2-module.dll").c_str(), own.c_str(), FALSE);
    const HMODULE own_h = LoadLibraryW(own.c_str());
    check(own_h && A->open_module(6, kstr("kiln-hooks-v2-own.dll"), &m) == KILN_ERR_UNAVAILABLE,
          "Kiln's own modules (kiln-*.dll) are not opened for hooks");
    if (own_h) FreeLibrary(own_h);
    check(GetModuleHandleW(L"kiln-hooks-v2-own.dll") == nullptr, "...and not pinned: it unloads");

    m = {};
    m.size = sizeof m;
    const KilnResult rc = A->open_module(6, kstr("HOOKS-V2-MODULE.DLL"), &m);
    const uintptr_t base = reinterpret_cast<uintptr_t>(dll);
    check(rc == KILN_OK && m.base == base && m.image_size > 0 && (m.flags & KILN_HOOKS_MODULE_PINNED) &&
              !(m.flags & KILN_HOOKS_MODULE_GAME) && m.code_sections >= 1 && m.code_lo <= mid_at && mid_at < m.code_hi,
          "open_module finds it by file name (any case), pins it and reports its code", std::to_string(rc));
    check(log_has("hooks: hooks-v2-module.dll [") && log_has("] opened for hooks by test"),
          "kiln.log names the module, its file in brackets as the overlap lines do, and who opened it", log_line("opened for hooks"));
    KilnHooksModule again{};
    again.size = sizeof again;
    const size_t opened_lines = log_count("opened for hooks");
    check(A->open_module(5, kstr("hooks-v2-module.dll"), &again) == KILN_OK && again.base == base &&
              log_count("opened for hooks") == opened_lines,
          "opening it again is the same module and logs nothing new");
    // pinned: every reference the test holds is given back (and more), the module stays
    for (int i = 0; i < 4; ++i) FreeLibrary(dll);
    check(GetModuleHandleW(L"hooks-v2-module.dll") == dll, "pinned: FreeLibrary no longer unloads it");

    check(A->mid2(6, base, &om, plus100, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT,
          "its headers are no hook target");
    check(A->mid2(6, reinterpret_cast<uintptr_t>(mi.data), &om, plus100, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT,
          "its read-only data is no hook target");
    check(A->mid2(6, base + m.image_size + 0x1000, &om, plus100, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT,
          "an address past its image is no hook target");
    KilnHandle hm = 0;
    check(A->mid2(6, mid_at, &om, plus100, nullptr, &hm) == KILN_OK && hm, "a mid hook inside its code is installed");
    take_order();
    check(mod_add(1) == 102 && take_order() == "X", "the mid hook runs inside the other module and changes a register");
    check(log_line("on hooks-v2-module.dll+0x").find(" [") != std::string::npos, "kiln.log names the link's place as module+offset [file]", log_line("on hooks-v2-module.dll+0x"));
    check(!log_has("on rva 0xffff"), "...not as an rva of the game");
    // v1 mid, raw and structured links work there too
    static int (*orig_twice)(int) = nullptr;
    static auto raw_twice = +[](int x) -> int { ran('R'); return orig_twice(x) * 2; };
    static auto s2 = +[](KilnHookCall2* c, void*) -> uintptr_t { ran('S'); c->args[0] += 10; return A->call_original2(c); };
    const auto orw = ord(2, "t/module-raw"), os2 = ord(1, "t/module-s2");
    const uintptr_t twice = reinterpret_cast<uintptr_t>(mi.twice);
    check(A->raw_detour(6, twice, &orw, reinterpret_cast<void*>(raw_twice), reinterpret_cast<void**>(&orig_twice), nullptr) == KILN_OK &&
              A->detour2(6, twice, &os2, 1, s2, nullptr, nullptr) == KILN_OK,
          "raw and structured detours on a function of the module");
    check(mod_twice(1) == 24 && take_order() == "RS", "both run in order, then the module's function once", "");
    static auto v1 = +[](KilnRegisters* r, void*) { r->rcx += 1000; ran('V'); };
    check(A->mid(6, mid_at, 5, v1, nullptr, nullptr) == KILN_OK && mod_add(1) == 1102 && take_order() == "VX",
          "a v1 mid link joins the mid hook's chain (priority 5 first)");
    // the map lists the targets with module and offset
    size_t len = 0;
    A->map_json(nullptr, 0, &len);
    std::string buf(len + 1, '\0');
    A->map_json(buf.data(), buf.size(), &len);
    const json j = json::parse(buf.data(), buf.data() + len, nullptr, false);
    bool row = false;
    char want[32];
    std::snprintf(want, sizeof want, "0x%llx", static_cast<unsigned long long>(mid_at - base));
    if (j.is_object())
        for (auto& t : j["targets"])
            if (lower(t.value("module", "")) == "hooks-v2-module.dll" && t.value("offset", "") == want && t["rva"].is_null())
                row = true;
    check(row, "the hook map lists the target with module, offset and rva null", want);
    // module_scan: the live bytes of its code
    uintptr_t hits[4] = {};
    uint32_t count = 0;
    const KilnResult sr = A->module_scan(base, kstr("41 BA 4D 3C 2B 1A 89 C8 83 C0 07 C3"), hits, 4, &count);
    check(sr == KILN_OK && count == 1 && hits[0] == reinterpret_cast<uintptr_t>(mi.marked),
          "module_scan finds the one match in its code", std::to_string(sr) + " / " + std::to_string(count));
    check(A->module_scan(base, kstr("41 BA 4D 3C 2B 1A 89 C8 83 C0 08 C3"), hits, 4, &count) == KILN_ERR_NOT_FOUND && count == 0,
          "a pattern that is not there: not found");
    check(A->module_scan(base + 0x10, kstr("41 BA"), hits, 4, &count) == KILN_ERR_INVALID_ARGUMENT &&
              A->module_scan(base, kstr("zz"), hits, 4, &count) == KILN_ERR_INVALID_ARGUMENT,
          "module_scan wants an opened module's base and a valid pattern");
    // the game's exe: reported, not pinned; an address of the exe outside the game's image stays refused
    KilnHooksModule game{};
    game.size = sizeof game;
    check(A->open_module(6, kstr(exe_name_lower().c_str()), &game) == KILN_OK && (game.flags & KILN_HOOKS_MODULE_GAME) &&
              !(game.flags & KILN_HOOKS_MODULE_PINNED),
          "the game's exe answers as the game, nothing pinned");
    check(A->mid2(6, reinterpret_cast<uintptr_t>(&kiln_check_call), &om, plus100, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT,
          "the exe's code outside the game's image is still refused");
    // typed links stay the game's: there is no exe code to check a descriptor against in another module
    KilnSigArg targ{};
    targ.name = kstr("x");
    targ.kind = KILN_SIG_S32;
    KilnSig tsig{};
    tsig.size = sizeof tsig;
    tsig.argc = 1;
    tsig.args = &targ;
    tsig.ret_kind = KILN_SIG_S32;
    static auto typed_fn = +[](KilnCallFrame*, void*) -> uintptr_t { return KILN_TYPED_CONTINUE; };
    const auto oty = ord(0, "t/module-typed");
    check(A->detour_typed_checked(6, twice, &oty, &tsig, typed_fn, nullptr, nullptr) == KILN_HOOKS_ERR_SIG_UNKNOWN &&
              log_has("typed hook on t/module-typed refused: typed hooks check their descriptor against the game exe's code"),
          "a typed hook inside the module is refused with a reason (its descriptor needs the game's code)");
    check(A->fingerprint(twice, nullptr, 0, &len) == KILN_ERR_INVALID_ARGUMENT, "fingerprint stays the game's code");
    // read_original and code_state compare with the exe file's code: they do not apply inside another module
    uint8_t orig[8];
    std::memset(orig, 0x55, sizeof orig);
    uint32_t cstate = 0x77;
    uint64_t cgen = 0x77;
    check(A->read_original(twice, orig, sizeof orig) == KILN_ERR_INVALID_ARGUMENT && orig[0] == 0x55 && orig[7] == 0x55 &&
              A->code_state(twice, 8, &cstate, &cgen) == KILN_ERR_INVALID_ARGUMENT && cstate == 0x77 && cgen == 0x77,
          "read_original and code_state refuse an address in the opened module and write nothing");
    A->revoke_owner(6);
    check(mod_add(1) == 2 && mod_twice(1) == 2 && take_order().empty(), "revoked: the module's functions run as before");
}

// ---- ur8 finding 6: the target cap (its own process: it uses up every target slot)
void test_target_cap() {
    std::puts("-- every target slot used: a new address is refused and the plugins can tell; hooked addresses still take links");
    static auto pass = +[](KilnHookCall2* c, void*) -> uintptr_t { return A->call_original2(c); };
    static int (*orig2)(int) = nullptr;
    static auto plus10 = +[](int x) -> int { return orig2(x) + 10; };
    const auto o = ord(1, "t/cap");
    KilnHooksStats st{};
    st.size = sizeof st;
    const KilnResult sr0 = A->stats(&st);
    check(sr0 == KILN_OK && st.targets == 0 && st.targets_cap == chain::kMaxTargets && !kiln::hooks_targets_full(A),
          "an empty registry reports its target cap and is not full", std::to_string(st.targets_cap));
    const uintptr_t first = reinterpret_cast<uintptr_t>(game_many);
    size_t made = 0;
    KilnResult last = KILN_OK;
    for (size_t i = 0; i < chain::kMaxTargets + 5 && last == KILN_OK; ++i) {
        last = A->detour2(6, first + 32 * i, &o, 1, pass, nullptr, nullptr);
        if (last == KILN_OK) ++made;
    }
    check(made == chain::kMaxTargets && last == KILN_ERR_UNAVAILABLE, "512 addresses, then the next one is refused with UNAVAILABLE",
          std::to_string(made) + " / " + std::to_string(last));
    check(log_has("no free target slot"), "kiln.log says why");
    st = {};
    st.size = sizeof st;
    const KilnResult sr1 = A->stats(&st);
    check(sr1 == KILN_OK && st.targets == st.targets_cap && st.targets_cap == 512 && kiln::hooks_targets_full(A),
          "stats: targets == targets_cap, and the client header says the table is full",
          std::to_string(st.targets) + "/" + std::to_string(st.targets_cap));
    // an older client's stats size gets links_used / links_cap but no targets_cap
    KilnHooksStats older{};
    older.size = static_cast<uint32_t>(offsetof(KilnHooksStats, targets_cap));
    check(A->stats(&older) == KILN_OK && older.links_cap == chain::kMaxLinks && older.targets_cap == 0 && older.targets == 512,
          "an older stats size still gets its fields and no targets_cap");
    // an address that is hooked already takes more links, and the chain runs
    const auto o2 = ord(2, "t/cap-more");
    const KilnResult more = A->raw_detour(4, first + 32 * 3, &o2, reinterpret_cast<void*>(plus10), reinterpret_cast<void**>(&orig2), nullptr);
    check(more == KILN_OK && reinterpret_cast<int (*)(int)>(first + 32 * 3)(1) == 12, "a hooked address still takes a link and the chain runs",
          std::to_string(more));
    check(A->raw_detour(4, first + 32 * 512, &o2, reinterpret_cast<void*>(plus10), reinterpret_cast<void**>(&orig2), nullptr) == KILN_ERR_UNAVAILABLE,
          "the refused address stays refused");
}

// ---- finding 4c: the link-slot cap (its own process: it uses up every slot)
void test_slots() {
    std::puts("-- every link slot used: one warning at 75%, one at 100%, then new links are refused, revivals still work");
    static auto sfn = +[](KilnHookCall2* c, void*) -> uintptr_t { return A->call_original2(c); };
    const uintptr_t ts[] = {reinterpret_cast<uintptr_t>(&game_ord1), reinterpret_cast<uintptr_t>(&game_ord2),
                            reinterpret_cast<uintptr_t>(&game_ord3), reinterpret_cast<uintptr_t>(&game_ord4),
                            reinterpret_cast<uintptr_t>(&game_late1), reinterpret_cast<uintptr_t>(&game_late2),
                            reinterpret_cast<uintptr_t>(&game_late3), reinterpret_cast<uintptr_t>(&game_late4)};
    const auto o = ord(0, "t/slot");
    KilnResult last = KILN_OK;
    size_t made = 0;
    for (uintptr_t i = 0; last == KILN_OK && i < chain::kMaxLinks + 10; ++i) {
        KilnHandle h = 0;
        last = A->detour2(6, ts[i % 8], &o, 1, sfn, reinterpret_cast<void*>(i + 1), &h);
        if (last == KILN_OK) ++made, A->revoke(h);
    }
    check(made == chain::kMaxLinks && last == KILN_ERR_UNAVAILABLE, "65536 links, then refused", std::to_string(made));
    check(log_count("of 65536 link slots are used") == 1 && log_count("all 65536 link slots are used") == 1,
          "one warning at 75% and one at 100%");
    KilnHandle h = 0;
    check(A->detour2(6, ts[3], &o, 1, sfn, reinterpret_cast<void*>(uintptr_t{4}), &h) == KILN_OK && game_ord4(1) == 7,
          "a revoked handler can still be installed again (its slot is revived)");
    KilnHooksStats st{};
    st.size = sizeof st;
    A->stats(&st);
    check(st.links_used == st.links_cap && st.links_cap == 65536 && st.handlers == 1, "stats: every slot used, one live link");
}
}  // namespace

// ---------------------------------------------------------------------------------------------------------------------
// ---------------------------------------------------------------------------------------------------------------------
// kiln.internal.hooks: code a Kiln service protects for its engine calls (hooks_protect_internal.h).
extern "C" {
int game_asm_pr_a(int);
int game_asm_pr_b(int);
int game_asm_pr_c(int);
int game_asm_pr_d(int);
int game_asm_pr_e(int);
int game_asm_pr_f(int);
int game_asm_pr_h(int);
int game_asm_pr_g(int);
int game_asm_pr_i(int);
extern char game_prot_many[];
}
__asm__(".intel_syntax noprefix\n.section .game,\"xr\"\n" GAME_ASM(game_asm_pr_a) GAME_ASM(game_asm_pr_b) GAME_ASM(game_asm_pr_c)
            GAME_ASM(game_asm_pr_d) GAME_ASM(game_asm_pr_e) GAME_ASM(game_asm_pr_f) GAME_ASM(game_asm_pr_h)
                GAME_ASM(game_asm_pr_g) GAME_ASM(game_asm_pr_i) ".text\n");
// 16 more for the race of first installs against protect.
__asm__(".intel_syntax noprefix\n.section .game,\"xr\"\n.balign 32, 0xCC\n"
        ".globl game_prot_many\n.def game_prot_many; .scl 2; .type 32; .endef\ngame_prot_many:\n"
        ".rept 16\n  push rbx\n  sub rsp, 0x20\n  mov eax, ecx\n  add eax, 1\n  add rsp, 0x20\n  pop rbx\n  ret\n  .balign 32, 0xCC\n.endr\n"
        ".text\n");

// The core's owner-retiring notification for `o` (what owner_revoke does after marking it dead).
void retire_owner(KilnOwner o) {
    g_retired.insert(o);
    for (auto& [fn, user] : g_retiring) fn(o, user);
}

// ---- bugs-1206: a revoked owner installs nothing. A thread its mod left running (a stopped Greeneye generation's, say)
// must not put a link or a patch of the dead owner into the game after its revoke: every hook kind and patch answer
// KILN_ERR_REVOKED and write nothing, while a live owner still installs on the same target. An install racing its
// owner's revoke either lands before the revoke_owner that follows the revoke (and goes with it) or is refused.
void test_revoked_owner() {
    std::puts("-- a revoked owner installs nothing: raw, structured, v1, mid and patch answer KILN_ERR_REVOKED");
    const uintptr_t t = reinterpret_cast<uintptr_t>(&game_revoked);
    retire_owner(13);
    static uint64_t (*orig)(uint64_t) = nullptr;
    static auto raw = +[](uint64_t x) -> uint64_t { ran('X'); return orig(x) + 1000; };
    static auto structured = +[](KilnHookCall2* c, void*) -> uintptr_t { ran('Y'); return A->call_original2(c); };
    static auto v1 = +[](KilnHookCall* c, void*) -> uintptr_t { ran('Z'); return A->call_original(c); };
    static auto mid = +[](KilnRegisters*, void*) { ran('M'); };
    const auto o = ord(1, "t/revoked");
    KilnHandle h = 0;
    check(A->raw_detour(13, t, &o, reinterpret_cast<void*>(raw), reinterpret_cast<void**>(&orig), &h) == KILN_ERR_REVOKED && !h,
          "a revoked owner's raw link is refused");
    check(A->detour2(13, t, &o, 1, structured, nullptr, &h) == KILN_ERR_REVOKED && !h, "...its structured link");
    check(A->detour(13, t, 0, v1, nullptr, &h) == KILN_ERR_REVOKED && !h, "...its v1 detour");
    check(A->mid2(13, t, &o, mid, nullptr, &h) == KILN_ERR_REVOKED && !h, "...its mid link (v2)");
    check(A->mid(13, t, 0, mid, nullptr, &h) == KILN_ERR_REVOKED && !h, "...its mid hook (v1)");
    static uint8_t scratch[4] = {1, 2, 3, 4};
    const uint8_t bytes[2] = {9, 9};
    check(A->patch(13, reinterpret_cast<uintptr_t>(scratch), bytes, 2, &h) == KILN_ERR_REVOKED && !h && scratch[0] == 1,
          "...and its patch, which writes nothing");
    take_order();
    check(game_revoked(2) == 25 && take_order().empty(), "nothing of the revoked owner runs");
    check(A->raw_detour(6, t, &o, reinterpret_cast<void*>(raw), reinterpret_cast<void**>(&orig), &h) == KILN_OK && h,
          "a live owner still hooks the same target");
    take_order();
    check(game_revoked(2) == 1025 && take_order() == "X", "...and its link runs");
    A->revoke(h);
}

// ---- since 0.2.0-dev.32.15 (pr-q3): an entry link lands where a function starts. The host (boot.cpp: sigdb's exception
// table) is asked before an entry link (raw, structured, v1, typed) on a target in the exe is written; a refusal is
// KILN_ERR_UNAVAILABLE with nothing written and its reason for the thread (entry_refusal). Mid links are never asked, nor
// targets in another module (the exe's table says nothing about them).
std::vector<uintptr_t> g_entry_asked;
std::vector<KilnOwner> g_entry_owners;  // the link's owner, as the host is told it (it holds that owner's definitions)
uintptr_t g_entry_refuse = 0;
const char* const kEntryWhy = "t/entry: rva 0x10 is 0x5 bytes into the function at rva 0xb, not where a function starts";
bool entry_check_fake(KilnOwner owner, uintptr_t target, std::string* why) {
    g_entry_asked.push_back(target);
    g_entry_owners.push_back(owner);
    if (target != g_entry_refuse) return true;
    *why = kEntryWhy;
    return false;
}

void test_entry_check() {
    std::puts("-- the host's entry check: a refused entry link writes nothing; mid links and other modules are not asked");
    const uintptr_t refuse = reinterpret_cast<uintptr_t>(&game_entry), allow = reinterpret_cast<uintptr_t>(&game_entry_ok);
    g_entry_refuse = refuse;
    g_entry_asked.clear();
    g_entry_owners.clear();
    chain::set_entry_check(&entry_check_fake);
    uint8_t before[16];
    std::memcpy(before, reinterpret_cast<const void*>(refuse), sizeof before);
    const size_t c0 = chain::code_bytes_used(), l0 = log_count("refused, nothing written");
    static uint64_t (*orig)(uint64_t) = nullptr;
    static auto raw = +[](uint64_t x) -> uint64_t {
        ran('R');
        return orig(x) + 1000;
    };
    static auto s2 = +[](KilnHookCall2* c, void*) -> uintptr_t {
        ran('S');
        return A->call_original2(c);
    };
    static auto v1 = +[](KilnHookCall* c, void*) -> uintptr_t {
        ran('V');
        return kiln::hooks::chain::call_original_v1(c);
    };
    const auto orw = ord(0, "t/entry-raw"), os2 = ord(0, "t/entry-s2"), om = ord(0, "t/entry-mid");
    check(A->raw_detour(6, refuse, &orw, reinterpret_cast<void*>(raw), reinterpret_cast<void**>(&orig), nullptr) ==
                  KILN_ERR_UNAVAILABLE &&
              chain::entry_refusal() == kEntryWhy,
          "a raw link the check refuses: unavailable, the reason is the thread's", chain::entry_refusal());
    check(A->detour2(6, refuse, &os2, 1, s2, nullptr, nullptr) == KILN_ERR_UNAVAILABLE &&
              A->detour(6, refuse, 0, v1, nullptr, nullptr) == KILN_ERR_UNAVAILABLE,
          "structured and v1 links too");
    check(g_entry_owners == std::vector<KilnOwner>{6, 6, 6}, "the host is told each link's owner");
    check(std::memcmp(before, reinterpret_cast<const void*>(refuse), sizeof before) == 0 && chain::code_bytes_used() == c0 &&
              chain::chain_of(refuse).empty(),
          "nothing was written: the function's bytes, no stub, no link");
    check(log_count("refused, nothing written") == l0 + 1 && log_has("hooks: raw hook \"t/entry-raw\" by test on rva 0x") &&
              log_has(kEntryWhy),
          "kiln.log names the first refusal at an address once, with the reason", log_line("refused, nothing written"));
    check(game_entry(2) == 11 && take_order().empty(), "the function runs as it is");
    g_entry_asked.clear();
    static auto mid = +[](KilnRegisters*, void*) { ran('M'); };
    check(A->mid2(6, refuse, &om, mid, nullptr, nullptr) == KILN_OK && g_entry_asked.empty() && chain::entry_refusal().empty(),
          "a mid link is never asked: it may land anywhere");
    check(game_entry(2) == 11 && take_order() == "M", "...and runs");
    g_entry_asked.clear();
    static uint64_t (*orig_ok)(uint64_t) = nullptr;
    static auto raw_ok = +[](uint64_t x) -> uint64_t {
        ran('K');
        return orig_ok(x) + 1000;
    };
    const auto ook = ord(0, "t/entry-ok");
    check(A->raw_detour(6, allow, &ook, reinterpret_cast<void*>(raw_ok), reinterpret_cast<void**>(&orig_ok), nullptr) == KILN_OK &&
              g_entry_asked.size() == 1 && g_entry_asked[0] == allow && game_entry_ok(2) == 1012 && take_order() == "K",
          "an entry link the check allows is asked once and written");
    if (const HMODULE dll = GetModuleHandleW(L"hooks-v2-module.dll")) {  // opened for hooks by test_foreign_module
        HooksModuleInfo mi{};
        const auto info = reinterpret_cast<void (*)(HooksModuleInfo*)>(reinterpret_cast<void*>(GetProcAddress(dll, "hooks_module_info")));
        if (info) info(&mi);
        g_entry_asked.clear();
        g_entry_refuse = reinterpret_cast<uintptr_t>(mi.twice);
        static int (*orig_m)(int) = nullptr;
        static auto raw_m = +[](int x) -> int { return orig_m(x); };
        const auto omod = ord(0, "t/entry-module");
        check(info && A->raw_detour(6, reinterpret_cast<uintptr_t>(mi.twice), &omod, reinterpret_cast<void*>(raw_m),
                                    reinterpret_cast<void**>(&orig_m), nullptr) == KILN_OK &&
                  g_entry_asked.empty(),
              "an entry link in another module is not asked: the rule is the game exe's");
    } else {
        check(false, "hooks-v2-module.dll is still loaded (test_foreign_module pinned it)");
    }
    chain::set_entry_check(nullptr);
    A->revoke_owner(6);
    take_order();
    check(A->raw_detour(6, refuse, &orw, reinterpret_cast<void*>(raw), reinterpret_cast<void**>(&orig), nullptr) == KILN_OK &&
              game_entry(2) == 1011 && take_order() == "R",
          "without a check the same link is written");
    A->revoke_owner(6);
}

// ---- since 0.2.0-dev.32.15 (pr-s4): mid-link site contracts. The host (boot.cpp: sigdb's site contracts) is asked
// before a mid link on a target in the exe is written; a refusal is KILN_ERR_UNAVAILABLE with nothing written and its
// reason for the thread. Entry links are never asked by it (the entry check is theirs).
std::vector<uintptr_t> g_site_asked;
uintptr_t g_site_refuse = 0;
const char* const kSiteWhy = "t/site: the mid-link site contract does not hold on this game build: r14 (read by the link): "
                             "the code before the site sets it with `mov r14, r9`, the contract accepts `mov r14d, r8d`";
bool site_check_fake(KilnOwner, uintptr_t target, std::string* why) {
    g_site_asked.push_back(target);
    if (target != g_site_refuse) return true;
    *why = kSiteWhy;
    return false;
}

void test_site_check() {
    std::puts("-- the host's site check: a refused mid link writes nothing; entry links are not asked by it");
    const uintptr_t refuse = reinterpret_cast<uintptr_t>(&game_site), allow = reinterpret_cast<uintptr_t>(&game_site_ok);
    g_site_refuse = refuse;
    g_site_asked.clear();
    chain::set_site_check(&site_check_fake);
    uint8_t before[16];
    std::memcpy(before, reinterpret_cast<const void*>(refuse), sizeof before);
    const size_t c0 = chain::code_bytes_used(), l0 = log_count("refused, nothing written");
    static auto mid = +[](KilnRegisters*, void*) { ran('M'); };
    const auto om = ord(0, "t/site-mid"), om2 = ord(0, "t/site-mid2"), ook = ord(0, "t/site-ok");
    check(A->mid2(6, refuse, &om, mid, nullptr, nullptr) == KILN_ERR_UNAVAILABLE && chain::entry_refusal() == kSiteWhy,
          "a mid link the check refuses: unavailable, the reason is the thread's", chain::entry_refusal());
    uint32_t unchecked = 7;
    check(A->mid2_checked(6, refuse, &om2, mid, nullptr, nullptr, &unchecked) == KILN_ERR_UNAVAILABLE,
          "mid2_checked too");
    check(std::memcmp(before, reinterpret_cast<const void*>(refuse), sizeof before) == 0 && chain::code_bytes_used() == c0 &&
              chain::chain_of(refuse).empty(),
          "nothing was written: the function's bytes, no stub, no link");
    check(log_count("refused, nothing written") == l0 + 1 && log_has("hooks: mid hook \"t/site-mid\" by test on rva 0x") &&
              log_has(kSiteWhy),
          "kiln.log names the first refusal at an address once, with the reason", log_line("refused, nothing written"));
    check(game_site(2) == 15 && take_order().empty(), "the function runs as it is");
    g_site_asked.clear();
    static uint64_t (*orig)(uint64_t) = nullptr;
    static auto raw = +[](uint64_t x) -> uint64_t {
        ran('R');
        return orig(x) + 1000;
    };
    const auto orw = ord(0, "t/site-raw");
    check(A->raw_detour(6, refuse, &orw, reinterpret_cast<void*>(raw), reinterpret_cast<void**>(&orig), nullptr) == KILN_OK &&
              g_site_asked.empty() && game_site(2) == 1015 && take_order() == "R",
          "an entry link is never asked by the site check (the entry check is its own)");
    A->revoke_owner(6);
    take_order();
    g_site_asked.clear();
    check(A->mid2(6, allow, &ook, mid, nullptr, nullptr) == KILN_OK && g_site_asked.size() == 1 && g_site_asked[0] == allow &&
              game_site_ok(2) == 16 && take_order() == "M",
          "a mid link the check allows is asked once and written");
    chain::set_site_check(nullptr);
    A->revoke_owner(6);
    take_order();
    check(A->mid2(6, refuse, &om, mid, nullptr, nullptr) == KILN_OK && game_site(2) == 15 && take_order() == "M",
          "without a check the same link is written");
    A->revoke_owner(6);
    take_order();
}

// ---- no memory within 2 GB of the game's code: the detour is a 14-byte jump, and the game may jump into its bytes
void take_memory_near(uintptr_t at, std::vector<void*>& reserved, std::vector<safetyhook::Allocation>& used) {
    constexpr uintptr_t kReach = uintptr_t{0x80000000} + 0x200000;
    const uintptr_t hi = at + kReach;
    for (uintptr_t p = at > kReach ? at - kReach : 0x10000; p < hi;) {
        MEMORY_BASIC_INFORMATION m{};
        if (!VirtualQuery(reinterpret_cast<void*>(p), &m, sizeof m)) break;
        const uintptr_t base = reinterpret_cast<uintptr_t>(m.BaseAddress), end = base + m.RegionSize;
        if (m.State == MEM_FREE) {
            const uintptr_t from = (std::max(p, base) + 0xFFFF) & ~uintptr_t{0xFFFF}, to = std::min(end, hi);
            if (from < to)  // reserved only: no memory is used
                if (void* r = VirtualAlloc(reinterpret_cast<void*>(from), to - from, MEM_RESERVE, PAGE_NOACCESS))
                    reserved.push_back(r);
        }
        p = std::max(end, p + 1);
    }
    // what the hook library had left in its own blocks there
    for (size_t size = 4096; size >= 16; size /= 2)
        while (auto a = safetyhook::Allocator::global()->allocate_near({reinterpret_cast<uint8_t*>(at)}, size))
            used.push_back(std::move(*a));
}

void test_no_memory_near() {
    std::puts("-- a mod's mid link where the function jumps into the bytes it replaces: written, one warning");
    static auto mid = +[](KilnRegisters*, void*) { ran('M'); };
    chain::set_own_owner(+[](KilnOwner o) { return o == 1; });  // 1: a service of Kiln's; 6: a mod
    const auto at = [](char* p) { return reinterpret_cast<uintptr_t>(p); };
    const auto on = [&](KilnOwner owner, char* p, const char* label) {
        const auto o = ord(0, label);
        return A->mid2(owner, at(p), &o, mid, nullptr, nullptr);
    };
    check(game_far_hit(0) == 116 && game_far_hit(1) == 20 && game_far_clean(1) == 20 && game_near_hit(0) == 118 &&
              game_near_hit(1) == 20, "the test's functions compute what they should");
    check(on(1, game_near_hit2_at, "t/near-own") == KILN_OK && !log_has("replaces (rva"), "Kiln's own link: no look, no line");
    check(on(6, game_near_hit_at, "t/near-hit") == KILN_OK && static_cast<uint8_t>(game_near_hit_at[0]) == 0xE9,
          "a mod's link is written all the same");
    check(log_count("the function around it jumps into the 6 bytes it replaces (rva 0x") == 1 && log_has("jumps to +3)"),
          "one warning names the place and the jump", log_line("the function around it"));
    check(on(6, game_near_hit_at, "t/near-hit-2") == KILN_OK && log_count("the function around it") == 1,
          "a second link on it writes nothing and says nothing");

    std::puts("-- no memory within 2 GB: the 14-byte jump is refused where the function jumps into its bytes");
    uint8_t before[32], now[32];
    std::memcpy(before, game_far_hit_at, sizeof before);
    std::vector<void*> reserved;
    std::vector<safetyhook::Allocation> used;
    take_memory_near(at(game_far_hit_at), reserved, used);
    const auto cell = chain::code_bytes_used();
    const KilnResult hit = on(1, game_far_hit_at, "t/far-hit");
    std::memcpy(now, game_far_hit_at, sizeof now);
    const std::string why = chain::entry_refusal();
    check(hit == KILN_ERR_UNAVAILABLE && std::memcmp(before, now, sizeof now) == 0 && chain::chain_of(at(game_far_hit_at)).empty(),
          "refused, and not one byte was written", std::to_string(hit));
    check(why.find("no memory is free within 2 GB") == 0 && why.find("would replace 14 bytes") != std::string::npos &&
              why.find("jumps to +11") != std::string::npos, "the reason names the jump", why);
    if (hit != KILN_OK) check(game_far_hit(0) == 116 && game_far_hit(1) == 20 && take_order().empty(), "the function runs as it is");
    const auto after = chain::code_bytes_used();
    check(on(1, game_far_hit_at, "t/far-hit") == KILN_ERR_UNAVAILABLE && chain::code_bytes_used() == after,
          "asked again: refused again, no stub memory lost", std::to_string(after - cell));
    check(log_count("refused, nothing written: no memory is free") == 1, "kiln.log says it once",
          log_line("refused, nothing written: no memory is free"));
    check(on(1, game_far_clean_at, "t/far-clean") == KILN_OK && static_cast<uint8_t>(game_far_clean_at[0]) == 0xFF &&
              game_far_clean(1) == 20 && take_order() == "M", "a place nothing jumps into gets the 14-byte jump and works");
    used.clear();
    for (void* r : reserved) VirtualFree(r, 0, MEM_RELEASE);
    check(on(1, game_far_hit_at, "t/far-hit") == KILN_OK && static_cast<uint8_t>(game_far_hit_at[0]) == 0xE9 &&
              game_far_hit(0) == 116 && take_order().empty() && game_far_hit(1) == 20 && take_order() == "M",
          "with memory near again the same request gets the 5-byte jump, and the jump into the function works");
    chain::set_own_owner(nullptr);
    A->revoke_owner(1);
    A->revoke_owner(6);
}

void test_protected_ranges() {
    std::puts("-- kiln.internal.hooks: code protected for engine calls refuses installs, patches and writes over it");
    namespace code = kiln::hooks::code;
    const KilnHooksInternalApi* I = kiln::hooks::internal_table();
    check(I && I->header.size == sizeof(KilnHooksInternalApi) && I->header.size == 40 &&
              I->header.version == KILN_HOOKS_INTERNAL_VERSION && I->protect_code_ranges && I->describe_code_conflict &&
              I->patch_code && I->unpatch_code,
          "kiln.internal.hooks v2: protect_code_ranges, the diagnostic entry, patch_code and unpatch_code available");
    const size_t base_count = code::registry().protected_count();
    const KilnStr why{"engine call PropSpawnSubmit", 27};
    auto protect = [&](KilnOwner o, uintptr_t at, size_t n) {
        const KilnCodeRange r{at, n};
        return I->protect_code_ranges(o, &r, 1, why);
    };
    auto bytes_of = [](uintptr_t at, uint8_t* out) { std::memcpy(out, reinterpret_cast<const void*>(at), 16); };
    auto same_as = [](uintptr_t at, const uint8_t* bytes) { return !std::memcmp(reinterpret_cast<const void*>(at), bytes, 16); };
    auto state_of = [](uintptr_t at, size_t n) {
        uint32_t s = 99;
        uint64_t g = 0;
        return A->code_state(at, n, &s, &g) == KILN_OK ? s : 99u;
    };
    static int (*cont)(int) = nullptr;
    static auto raw = +[](int x) { return cont(x); };
    static auto v1 = +[](KilnHookCall* c, void*) -> uintptr_t { return A->call_original(c); };
    static auto v2fn = +[](KilnHookCall2* c, void*) -> uintptr_t { return A->call_original2(c); };
    static auto midfn = +[](KilnRegisters*, void*) {};
    static auto typed = +[](KilnCallFrame*, void*) -> uintptr_t { return 0; };
    const KilnHookOrder o = ord(0, "pr");
    const std::string refused_line = "would write over code that service:kiln-world.dll protected for an engine call (engine call PropSpawnSubmit)";

    // A protected function: every kind of link, at its entry and inside the range, refused; nothing written, no thread
    // stopped, no target made.
    const uintptr_t a = reinterpret_cast<uintptr_t>(&game_asm_pr_a);
    snapshot_file(reinterpret_cast<void*>(a));
    uint8_t a_file[16];
    bytes_of(a, a_file);
    check(protect(9, a, 16) == KILN_OK && code::registry().protected_count() == base_count + 1,
          "an ORIGINAL function's first 16 bytes are protected");
    check(log_has("service:kiln-world.dll protected 1 code range(s) (16 bytes) for an engine call (engine call PropSpawnSubmit)"),
          "kiln.log says who protected how much, and why");
    const size_t stops = log_count("hooks: detour on rva"), refusals = log_count(refused_line);
    const uint32_t targets = chain::stats().targets;
    KilnHandle h = 0;
    uint32_t unchecked = 7;
    const KilnResult r_raw = A->raw_detour(6, a, &o, reinterpret_cast<void*>(raw), reinterpret_cast<void**>(&cont), &h);
    const KilnResult r_v1 = A->detour(6, a, 0, v1, nullptr, &h);
    const KilnResult r_v2 = A->detour2(6, a, &o, 1, v2fn, nullptr, &h);
    const KilnResult r_mid = A->mid(6, a, 0, midfn, nullptr, &h);
    const KilnResult r_mid2 = A->mid2(6, a, &o, midfn, nullptr, &h);
    const KilnResult r_checked = A->mid2_checked(6, a, &o, midfn, nullptr, &h, &unchecked);
    const KilnResult r_typed = chain::install_typed(6, a, chain::Order{}, 0, typed, nullptr, &h);
    const KilnResult r_inside = A->mid2(6, a + 5, &o, midfn, nullptr, &h);
    check(r_raw == KILN_ERR_UNAVAILABLE && r_v1 == KILN_ERR_UNAVAILABLE && r_v2 == KILN_ERR_UNAVAILABLE &&
              r_mid == KILN_ERR_UNAVAILABLE && r_mid2 == KILN_ERR_UNAVAILABLE && r_checked == KILN_ERR_UNAVAILABLE &&
              unchecked == 0 && r_typed == KILN_ERR_UNAVAILABLE && r_inside == KILN_ERR_UNAVAILABLE,
          "raw, v1, detour2, mid, mid2, mid2_checked and typed links on it, and a mid link inside it: KILN_ERR_UNAVAILABLE",
          std::to_string(r_raw) + " " + std::to_string(r_v1) + " " + std::to_string(r_v2) + " " + std::to_string(r_mid) + " " +
              std::to_string(r_mid2) + " " + std::to_string(r_checked) + "/" + std::to_string(unchecked) + " " +
              std::to_string(r_typed) + " " + std::to_string(r_inside));
    check(same_as(a, a_file) && state_of(a, 16) == KILN_CODE_ORIGINAL && game_asm_pr_a(41) == 42,
          "...nothing was written: the bytes are the file's (ORIGINAL) and the function runs");
    check(log_count("hooks: detour on rva") == stops && chain::stats().targets == targets,
          "...no thread was stopped and no target was made");
    check(log_count(refused_line) == refusals + 4 && log_has("raw hook on rva") && log_has("by test refused, nothing written") &&
              log_has("[refusal 8 of this owner over this range"),
          "...the 1st, 2nd, 4th and 8th of these 8 refusals are one kiln.log line each, naming the hook, its owner, the "
          "protecting service and the reason",
          std::to_string(log_count(refused_line) - refusals) + " lines");

    // Patches and writes: refused over the range, allowed beside it.
    const uint8_t x = 0xCC;
    KilnHandle p = 0;
    check(A->patch(5, a + 4, &x, 1, &p) == KILN_ERR_UNAVAILABLE && A->patch(5, a - 2, a_file, 3, &p) == KILN_ERR_UNAVAILABLE &&
              A->patch(5, a + 15, a_file, 2, &p) == KILN_ERR_UNAVAILABLE,
          "a patch inside it, or over either edge: KILN_ERR_UNAVAILABLE");
    check(A->write(a + 15, &x, 1) == KILN_ERR_UNAVAILABLE && A->write(a - 1, a_file, 2) == KILN_ERR_UNAVAILABLE,
          "a write inside it, or over its first byte: KILN_ERR_UNAVAILABLE");
    check(same_as(a, a_file) && state_of(a, 16) == KILN_CODE_ORIGINAL, "...nothing was written");
    check(log_has("patch of 1 byte(s) at rva 0x") &&
              log_has("by native:beta refused, nothing written: it overlaps code that service:kiln-world.dll protected for an engine call (engine call PropSpawnSubmit)") &&
              log_has("write of 1 byte(s) at rva 0x"),
          "...kiln.log names the patch or write, its owner, the protecting service and the reason");
    const uint8_t after = *reinterpret_cast<const uint8_t*>(a + 16), before = *reinterpret_cast<const uint8_t*>(a - 1);
    const uint8_t flipped = after ^ 0x7f;
    check(A->patch(6, a + 16, &flipped, 1, &p) == KILN_OK && *reinterpret_cast<const uint8_t*>(a + 16) == flipped &&
              A->unpatch(p) == KILN_OK && *reinterpret_cast<const uint8_t*>(a + 16) == after,
          "a patch right after the range (adjacent) is allowed");
    check(A->write(a - 1, &before, 1) == KILN_OK, "a write right before the range (adjacent) is allowed");

    // v2: patch_code / unpatch_code (kiln-content's stack and level guards): kiln.hooks' patch, recorded for code_state
    // and for hosted ShroudForge's list of Kiln's own changes (code_changes), refused over protected code like any patch
    {
        const auto listed = [](uintptr_t at, uint8_t original, uint8_t installed, uint64_t* generation) {
            std::vector<uint8_t> list(kiln::hooks::code_changes(nullptr, 0, nullptr));
            if (kiln::hooks::code_changes(list.data(), list.size(), generation) != list.size()) return false;
            const auto u32 = [&](size_t k) {
                return uint32_t(list[k]) | uint32_t(list[k + 1]) << 8 | uint32_t(list[k + 2]) << 16 | uint32_t(list[k + 3]) << 24;
            };
            for (size_t k = 0; k + 8 <= list.size();) {
                const uint32_t rva = u32(k), n = u32(k + 4);
                if (rva == at - kiln::g_image.base && n == 1 && list[k + 8] == original && list[k + 9] == installed) return true;
                k += 8 + 2 * size_t{n};
            }
            return false;
        };
        snapshot_file(reinterpret_cast<void*>(a + 16));  // the file's bytes there: the ones the code has now
        KilnHandle q = 0;
        check(I->patch_code(5, a + 4, &x, 1, &q) == KILN_ERR_UNAVAILABLE && !q && same_as(a, a_file),
              "v2 patch_code over protected code: KILN_ERR_UNAVAILABLE, nothing written");
        const uint64_t g0 = kiln::hooks::code_changes_generation();
        uint64_t lg = 0;
        check(I->patch_code(6, a + 16, &flipped, 1, &q) == KILN_OK && q &&
                  *reinterpret_cast<const uint8_t*>(a + 16) == flipped && state_of(a + 16, 1) == KILN_CODE_MANAGED,
              "v2 patch_code beside it: written, and code_state reads it MANAGED (Kiln's own)");
        const uint64_t g1 = kiln::hooks::code_changes_generation();
        check(g1 != g0 && listed(a + 16, after, flipped, &lg) && lg == g1,
              "...the code-change generation moved, and the list hosted ShroudForge reads holds it (rva, file byte, "
              "installed byte) with that generation");
        const uint64_t g_observed = kiln::hooks::code_changes_generation();
        state_of(a, 16);
        state_of(a + 16, 1);
        check(kiln::hooks::code_changes_generation() == g_observed,
              "...code_state observations do not move it (only a recorded change does)");
        check(I->unpatch_code(q) == KILN_OK && *reinterpret_cast<const uint8_t*>(a + 16) == after &&
                  kiln::hooks::code_changes_generation() != g1 && !listed(a + 16, after, flipped, nullptr),
              "v2 unpatch_code: the byte goes back, the generation moves and the list no longer holds it");
        check(I->unpatch_code(q) == KILN_ERR_NOT_FOUND, "...a second unpatch_code: KILN_ERR_NOT_FOUND");
        check(I->patch_code(0, a + 16, &flipped, 1, &q) == KILN_ERR_INVALID_ARGUMENT &&
                  I->patch_code(6, a + 16, &flipped, 1, nullptr) == KILN_ERR_INVALID_ARGUMENT &&
                  *reinterpret_cast<const uint8_t*>(a + 16) == after,
              "v2 patch_code without an owner or a handle out: KILN_ERR_INVALID_ARGUMENT, nothing written");
    }

    // A mod retrying a refused hook every tick does not flood kiln.log: per requesting owner and protected range, the
    // 1st, 2nd, 4th, 8th, ... refusal is logged.
    {
        const std::string by7 = "by shroudtopia:modx refused", by8 = "by emf:mody refused";
        const size_t l7 = log_count(by7), l8 = log_count(by8);
        bool all_refused = true;
        for (int i = 0; i < 20; ++i) all_refused = all_refused && A->mid2(7, a, &o, midfn, nullptr, &h) == KILN_ERR_UNAVAILABLE;
        check(all_refused && log_count(by7) == l7 + 5 && log_has("[refusal 16 of this owner over this range"),
              "20 refused retries of one owner on one protected range: 5 kiln.log lines (1st, 2nd, 4th, 8th, 16th)",
              std::to_string(log_count(by7) - l7) + " lines");
        check(A->mid2(8, a, &o, midfn, nullptr, &h) == KILN_ERR_UNAVAILABLE && log_count(by8) == l8 + 1,
              "...another owner's first refusal there is logged");
        const uintptr_t g = reinterpret_cast<uintptr_t>(&game_asm_pr_g);
        snapshot_file(reinterpret_cast<void*>(g));
        check(protect(11, g, 16) == KILN_OK && A->mid2(7, g, &o, midfn, nullptr, &h) == KILN_ERR_UNAVAILABLE &&
                  log_count(by7) == l7 + 6,
              "...and so is the same owner's first refusal over another protected range");
        bool writes_refused = true;
        const size_t lw = log_count("write of 1 byte(s) at rva 0x");
        for (int i = 0; i < 9; ++i) writes_refused = writes_refused && A->write(g + 3, &x, 1) == KILN_ERR_UNAVAILABLE;
        check(writes_refused && log_count("write of 1 byte(s) at rva 0x") == lw + 4, "9 refused writes there: 4 lines",
              std::to_string(log_count("write of 1 byte(s) at rva 0x") - lw) + " lines");
    }

    // A Kiln patch that put the file's bytes back over another patch still counts: unpatch is not checked, and undoing
    // it would change the code. Such a range reads ORIGINAL but is not protected.
    {
        const uintptr_t i = reinterpret_cast<uintptr_t>(&game_asm_pr_i);
        snapshot_file(reinterpret_cast<void*>(i));
        uint8_t i_file[16];
        bytes_of(i, i_file);
        const uint8_t flip = i_file[8] ^ 0x7f;
        KilnHandle lower = 0, upper = 0;
        const size_t count_i = code::registry().protected_count();
        check(A->patch(6, i + 8, &flip, 1, &lower) == KILN_OK && A->patch(6, i + 8, i_file + 8, 1, &upper) == KILN_OK &&
                  same_as(i, i_file) && state_of(i, 16) == KILN_CODE_ORIGINAL,
              "a patch, and a second one over it with the file's byte: the code reads ORIGINAL");
        check(protect(11, i, 16) == KILN_ERR_UNAVAILABLE && code::registry().protected_count() == count_i,
              "...but it is not protected: the patches are Kiln's (MANAGED)");
        check(A->unpatch(upper) == KILN_OK && *reinterpret_cast<const uint8_t*>(i + 8) == flip && A->unpatch(lower) == KILN_OK &&
                  same_as(i, i_file),
              "...undoing the upper patch writes the lower one's byte back (what a protection would have let through)");
        check(protect(11, i, 16) == KILN_OK && code::registry().protected_count() == count_i + 1,
              "with both patches gone it is protected");
    }

    // The detour's whole extent counts: hooking B shows how many bytes a detour on this code writes (a 5-byte jump or a
    // 14-byte one; GAME_ASM's instructions end at 1, 5, 7, 10 and 14).
    const uintptr_t b = reinterpret_cast<uintptr_t>(&game_asm_pr_b), c = reinterpret_cast<uintptr_t>(&game_asm_pr_c),
                    d = reinterpret_cast<uintptr_t>(&game_asm_pr_d);
    for (uintptr_t f : {b, c, d}) snapshot_file(reinterpret_cast<void*>(f));
    static int (*cont_b)(int) = nullptr;
    static int (*cont_c)(int) = nullptr;
    static auto raw_b = +[](int x) { return cont_b(x); };
    static auto raw_c = +[](int x) { return cont_c(x); };
    check(A->raw_detour(6, b, &o, reinterpret_cast<void*>(raw_b), reinterpret_cast<void**>(&cont_b), &h) == KILN_OK,
          "an unprotected function takes a detour");
    const uint8_t first = *reinterpret_cast<const uint8_t*>(b);
    const size_t len = first == 0xE9 ? 5 : 14;
    check(first == 0xE9 || first == 0xFF, "...a 5- or 14-byte jump", "first byte " + std::to_string(first) + ", " + std::to_string(len) + " bytes");
    uint8_t c_file[16], d_file[16];
    bytes_of(c, c_file);
    bytes_of(d, d_file);
    check(protect(11, c + len, 1) == KILN_OK && protect(11, d + len - 1, 1) == KILN_OK, "C and D protected right after, and at the end of, a detour's bytes");
    const size_t stops_c = log_count("hooks: detour on rva");
    check(A->raw_detour(6, c, &o, reinterpret_cast<void*>(raw_c), reinterpret_cast<void**>(&cont_c), &h) == KILN_OK &&
              game_asm_pr_c(41) == 42 && state_of(c + len, 1) == KILN_CODE_ORIGINAL && log_count("hooks: detour on rva") == stops_c + 1,
          "a detour whose bytes end right before protected code is placed (adjacent), with the threads stopped as usual");
    check(A->raw_detour(6, d, &o, reinterpret_cast<void*>(raw), reinterpret_cast<void**>(&cont), &h) == KILN_ERR_UNAVAILABLE &&
              same_as(d, d_file) && state_of(d, 16) == KILN_CODE_ORIGINAL && log_count("hooks: detour on rva") == stops_c + 1,
          "a detour whose last byte would cover protected code is refused (its first byte is free): nothing written, no stop");

    // MANAGED or FOREIGN first: nothing is protected.
    const uintptr_t e = reinterpret_cast<uintptr_t>(&game_asm_pr_e), f = reinterpret_cast<uintptr_t>(&game_asm_pr_f);
    snapshot_file(reinterpret_cast<void*>(e));
    snapshot_file(reinterpret_cast<void*>(f));
    static int (*cont_e)(int) = nullptr;
    static auto raw_e = +[](int x) { return cont_e(x); };
    const size_t count_e = code::registry().protected_count();
    check(A->raw_detour(6, e, &o, reinterpret_cast<void*>(raw_e), reinterpret_cast<void**>(&cont_e), &h) == KILN_OK &&
              protect(9, e, 16) == KILN_ERR_UNAVAILABLE && code::registry().protected_count() == count_e,
          "a function a Kiln mod hooked first (MANAGED) is not protected: the engine call stays unavailable");
    check(A->mid2(6, e, &o, midfn, nullptr, nullptr) == KILN_OK, "...and its target keeps taking links");
    uint8_t f_file[16];
    bytes_of(f, f_file);
    const uint8_t fx = f_file[8] ^ 0x7f;
    check(A->patch(6, f + 8, &fx, 1, &p) == KILN_OK && protect(9, f, 16) == KILN_ERR_UNAVAILABLE &&
              code::registry().protected_count() == count_e,
          "a patched function (MANAGED) is not protected");
    check(A->unpatch(p) == KILN_OK && A->write(f + 8, &fx, 1) == KILN_OK && protect(9, f, 16) == KILN_ERR_UNAVAILABLE &&
              code::registry().protected_count() == count_e,
          "nor one another writer changed (FOREIGN)");
    check(A->write(f + 8, f_file + 8, 1) == KILN_OK && protect(9, f, 16) == KILN_OK && code::registry().protected_count() == count_e + 1,
          "with its bytes the file's again it is protected");

    // Idempotent; several owners; arguments; a dead owner.
    const size_t count = code::registry().protected_count();
    check(protect(9, a, 16) == KILN_OK && code::registry().protected_count() == count, "protecting the same range again adds nothing");
    check(protect(10, a, 16) == KILN_OK && code::registry().protected_count() == count + 1, "a second service protects it too");
    const KilnCodeRange outside{reinterpret_cast<uintptr_t>(&raw), 4}, zero{a, 0};
    check(I->protect_code_ranges(0, &outside, 1, why) == KILN_ERR_INVALID_ARGUMENT &&
              I->protect_code_ranges(9, &outside, 1, why) == KILN_ERR_INVALID_ARGUMENT &&
              I->protect_code_ranges(9, &zero, 1, why) == KILN_ERR_INVALID_ARGUMENT &&
              I->protect_code_ranges(9, nullptr, 1, why) == KILN_ERR_INVALID_ARGUMENT &&
              I->protect_code_ranges(9, &outside, 0, why) == KILN_ERR_INVALID_ARGUMENT &&
              I->protect_code_ranges(9, &zero, 1, KilnStr{nullptr, 0}) == KILN_ERR_INVALID_ARGUMENT &&
              code::registry().protected_count() == count + 1,
          "owner 0, code outside the game's .text, 0 bytes, no ranges or no reason: KILN_ERR_INVALID_ARGUMENT");

    // Retirement releases an owner's ranges, and only its own.
    retire_owner(9);
    check(code::registry().protected_count() == count + 1 - 2, "owner 9 retires: its 2 ranges are released");
    check(log_has("protected code range(s) of owner 9 released (the owner retired)"), "...kiln.log says so");
    check(A->raw_detour(6, a, &o, reinterpret_cast<void*>(raw), reinterpret_cast<void**>(&cont), &h) == KILN_ERR_UNAVAILABLE &&
              same_as(a, a_file),
          "owner 10 still protects A: still refused");
    check(protect(9, f, 16) == KILN_ERR_REVOKED, "a retired owner protects nothing (KILN_ERR_REVOKED)");
    retire_owner(10);
    const size_t stops_a = log_count("hooks: detour on rva");
    check(A->raw_detour(6, a, &o, reinterpret_cast<void*>(raw), reinterpret_cast<void**>(&cont), &h) == KILN_OK &&
              game_asm_pr_a(41) == 42 && state_of(a, 16) == KILN_CODE_MANAGED && log_count("hooks: detour on rva") == stops_a + 1,
          "owner 10 retires too: A takes its detour (threads stopped as usual), and reads MANAGED");
    check(protect(11, a, 16) == KILN_ERR_UNAVAILABLE, "...so protecting it now is refused: first come wins");

    // protect takes the code lock: it waits for a thread that holds it.
    {
        const uintptr_t at = reinterpret_cast<uintptr_t>(game_prot_many) + 32 * 15;
        snapshot_file(reinterpret_cast<void*>(at));
        std::atomic<int> phase{0};
        std::thread holder([&] {
            auto guard = code::registry().lock();
            phase = 1;
            while (phase.load() < 2) Sleep(1);
        });
        const bool holding = until([&] { return phase.load() >= 1; });
        std::atomic<bool> returned{false};
        KilnResult rc = KILN_ERR_INTERNAL;
        g_lock_reached = false;
        std::thread caller([&] {
            g_lock_watch = GetCurrentThreadId();
            rc = protect(11, at, 16);
            returned = true;
        });
        // the caller is at the lock the holder has: it can only wait (a protect that never takes it fails here)
        const bool waited = holding && until([] { return g_lock_reached.load(); }) && !returned.load();
        phase = 2;
        caller.join();
        g_lock_watch = 0;
        holder.join();
        check(waited && rc == KILN_OK, "protect waits for a thread holding kiln.hooks' code lock, then protects");
    }

    // A first install that holds the code lock (paused inside it, before it stops the threads) lands first: a protect
    // made meanwhile waits, then sees MANAGED and protects nothing.
    {
        const uintptr_t at = reinterpret_cast<uintptr_t>(&game_asm_pr_h);
        snapshot_file(reinterpret_cast<void*>(at));
        std::atomic<bool> done{false};
        KilnResult rc = KILN_ERR_INTERNAL;
        bool reached = false, done_in_pause = true;
        std::thread caller;
        g_pause_reader_read = false;
        g_pause_fn = [&] {
            g_lock_reached = false;
            caller = std::thread([&] {
                g_lock_watch = GetCurrentThreadId();
                g_pause_reader = GetCurrentThreadId();
                rc = protect(11, at, 16);
                done = true;
            });
            reached = until([] { return g_pause_reader_read.load(); });
            // its next step is the lock, which this install holds: once it is there, it can only wait
            reached = until([] { return g_lock_reached.load(); }) && reached;
            done_in_pause = done.load();
        };
        g_pause_at = at;
        g_pause_installer = GetCurrentThreadId();
        static int (*cont_h)(int) = nullptr;
        static auto raw_h = +[](int x) { return cont_h(x); };
        const size_t before_count = code::registry().protected_count();
        const KilnResult installed =
            A->raw_detour(6, at, &o, reinterpret_cast<void*>(raw_h), reinterpret_cast<void**>(&cont_h), &h);
        if (caller.joinable()) caller.join();
        g_pause_at = 0;
        g_pause_installer = 0;
        g_pause_reader = 0;
        g_lock_watch = 0;
        g_pause_fn = nullptr;
        check(installed == KILN_OK && reached && !done_in_pause,
              "a protect started while a first install holds the lock read the file's bytes, then waited");
        check(done && rc == KILN_ERR_UNAVAILABLE && code::registry().protected_count() == before_count &&
                  state_of(at, 16) == KILN_CODE_MANAGED && game_asm_pr_h(41) == 42,
              "...the install landed first: protect saw MANAGED and protected nothing", "rc " + std::to_string(rc));
    }

    // First installs (each stops every other thread) racing protects of the same functions: for each one exactly one of
    // the two wins, and a protected one never changes, while installs, patches and writes keep coming.
    {
        constexpr int kFns = 15;  // the 16th is the lock test's
        int protected_first = 0, installed_first = 0, both_or_neither = 0;
        std::vector<uintptr_t> guarded;
        for (int i = 0; i < kFns; ++i) {
            const uintptr_t at = reinterpret_cast<uintptr_t>(game_prot_many) + 32 * static_cast<uintptr_t>(i);
            snapshot_file(reinterpret_cast<void*>(at));
            uint8_t file[16];
            bytes_of(at, file);
            std::atomic<int> ready{0};
            KilnResult ri = KILN_ERR_INTERNAL, rp = KILN_ERR_INTERNAL;
            static auto many = +[](int x) { return x + 1; };
            std::thread installer([&] {
                ++ready;
                while (ready.load() < 2) {}
                ri = A->raw_detour(6, at, nullptr, reinterpret_cast<void*>(many), nullptr, nullptr);
            });
            std::thread protector([&] {
                ++ready;
                while (ready.load() < 2) {}
                if (i % 2) Sleep(0);
                rp = protect(11, at, 16);
            });
            installer.join();
            protector.join();
            const bool p_ok = rp == KILN_OK, i_ok = ri == KILN_OK;
            if (p_ok == i_ok) ++both_or_neither;
            else if (p_ok && same_as(at, file) && state_of(at, 16) == KILN_CODE_ORIGINAL) ++protected_first, guarded.push_back(at);
            else if (i_ok && state_of(at, 16) == KILN_CODE_MANAGED) ++installed_first;
            else ++both_or_neither;
        }
        check(both_or_neither == 0 && protected_first + installed_first == kFns,
              "15 first installs racing protects: each time exactly one wins, and the loser changed nothing",
              std::to_string(protected_first) + " protected first, " + std::to_string(installed_first) + " installed first");
        // The lock test's function is protected too, so the hammer below always has one, whichever way the race went.
        guarded.push_back(reinterpret_cast<uintptr_t>(game_prot_many) + 32 * 15);
        std::vector<std::array<uint8_t, 16>> files(guarded.size());
        for (size_t i = 0; i < guarded.size(); ++i) std::memcpy(files[i].data(), g_file.at(guarded[i]).data(), 16);
        std::atomic<bool> stop{false};
        std::atomic<unsigned> attempts{0}, landed{0};
        std::thread writer([&] {
            const uint8_t cc[2] = {0xCC, 0xCC};
            while (!stop.load())
                for (uintptr_t at : guarded) {
                    KilnHandle hp = 0;
                    if (A->raw_detour(6, at, nullptr, reinterpret_cast<void*>(raw), reinterpret_cast<void**>(&cont), nullptr) == KILN_OK) ++landed;
                    if (A->patch(6, at + 3, cc, 2, &hp) == KILN_OK) ++landed, A->unpatch(hp);
                    if (A->write(at + 9, cc, 1) == KILN_OK) ++landed;
                    attempts += 3;
                }
        });
        unsigned changed = 0;
        // the "engine call" compares the live code with its capture, over and over, while the attempts come
        while (!guarded.empty() && attempts.load() < 300)
            for (size_t i = 0; i < guarded.size(); ++i)
                if (!same_as(guarded[i], files[i].data())) ++changed;
        stop = true;
        writer.join();
        check(changed == 0 && landed == 0, "detours, patches and writes hammering the protected ones: none lands, no byte changes",
              std::to_string(attempts.load()) + " attempts on " + std::to_string(guarded.size()) + " function(s)");
    }

    retire_owner(11);
    check(code::registry().protected_count() == base_count, "every test owner retired: nothing stays protected");
}

// ---------------------------------------------------------------------------------------------------------------------
// raw_detour_ex: hooks that bring their own first instructions.
extern "C" {
int game_brought_jz(int);
int game_brought_jz2(int);
int game_brought_jz3(int);
int game_brought_park(int);
uint64_t game_brought_rip(uint64_t);
uint64_t g_brought_value = 1000;  // what game_brought_rip's first instruction loads
}
// f(0) = 100, f(x) = x + 1. The first 12 bytes hold a short jump: mov (4), sub (4), test (2), jz (2).
#define GAME_JZ(name)                                                                                                  \
    ".balign 32, 0xCC\n.globl " #name "\n.def " #name "; .scl 2; .type 32; .endef\n" #name ":\n"                       \
    "  mov dword ptr [rsp + 8], ecx\n  sub rsp, 0x28\n  test ecx, ecx\n  jz 1f\n  mov eax, ecx\n  add eax, 1\n"        \
    "  add rsp, 0x28\n  ret\n1:\n  mov eax, 100\n  add rsp, 0x28\n  ret\n"
__asm__(".intel_syntax noprefix\n.section .game,\"xr\"\n" GAME_JZ(game_brought_jz) GAME_JZ(game_brought_jz2)
            GAME_JZ(game_brought_jz3) GAME_JZ(game_brought_park)
        ".balign 32, 0xCC\n.globl game_brought_rip\n.def game_brought_rip; .scl 2; .type 32; .endef\ngame_brought_rip:\n"
        // f(x) = g_brought_value + x, starting with a RIP-relative load (7 bytes)
        "  mov rax, qword ptr [rip + g_brought_value]\n  add rax, rcx\n  ret\n  .balign 32, 0xCC\n.text\n");

using FnBr = uint64_t (*)(uint64_t);
template <int N>
struct LB {  // a raw link that records its letter and calls on
    static inline FnBr orig = nullptr;
    static uint64_t fn(uint64_t x) {
        ran(static_cast<char>('a' + N));
        return orig(x);
    }
};
uint64_t call_br(uintptr_t fn, uint64_t x) { return reinterpret_cast<FnBr>(fn)(x); }
// A raw link that revokes itself and then calls on: its own call is still inside when the last hook goes.
KilnHandle g_leaving = 0;
FnBr g_leaving_orig = nullptr;
uint64_t leaves_inside(uint64_t x) {
    A->revoke(g_leaving);
    ran('z');
    return g_leaving_orig(x);
}

// The instructions of a GAME_JZ function up to its short jump, with the jump written over two absolute ones: one back
// into the function and one to where it pointed (how a hand-relocating mod writes it).
std::array<uint8_t, 40> brought_for_jz(uintptr_t fn) {
    const auto* f = reinterpret_cast<const uint8_t*>(fn);
    std::array<uint8_t, 40> code{};
    std::memcpy(code.data(), f, 10);
    code[10] = 0x74, code[11] = 14;
    abs_jmp(code.data() + 12, f + 12);
    abs_jmp(code.data() + 26, f + 12 + static_cast<int8_t>(f[11]));
    return code;
}

std::string why_refused() {
    size_t len = 0;
    A->last_refusal(nullptr, 0, &len);
    std::string s(len + 1, '\0');
    A->last_refusal(s.data(), s.size(), &len);
    s.resize(len);
    return s;
}

// A target's row of the hook map, by the function's address.
json map_target(uintptr_t fn) {
    const json map = json::parse(chain::map_text({}, "test"), nullptr, false);
    char rva[24];
    std::snprintf(rva, sizeof rva, "0x%llx", static_cast<unsigned long long>(fn - kiln::g_image.base));
    if (map.is_object())
        for (const auto& t : map["targets"])
            if (t["rva"].is_string() && t["rva"].get<std::string>() == rva) return t;
    return json();
}

// Writes over game code as another loader would: no Kiln record of it.
void foreign_write(uintptr_t at, const uint8_t* bytes, size_t n) {
    DWORD old = 0;
    VirtualProtect(reinterpret_cast<void*>(at), n, PAGE_EXECUTE_READWRITE, &old);
    std::memcpy(reinterpret_cast<void*>(at), bytes, n);
    FlushInstructionCache(GetCurrentProcess(), reinterpret_cast<void*>(at), n);
    DWORD tmp = 0;
    VirtualProtect(reinterpret_cast<void*>(at), n, old, &tmp);
}

void test_brought_prologue() {
    std::puts("-- raw_detour_ex: a hook brings the first instructions itself");
    const auto rip = reinterpret_cast<uintptr_t>(&game_brought_rip), jz = reinterpret_cast<uintptr_t>(&game_brought_jz),
               jz2 = reinterpret_cast<uintptr_t>(&game_brought_jz2), jz3 = reinterpret_cast<uintptr_t>(&game_brought_jz3),
               park = reinterpret_cast<uintptr_t>(&game_brought_park);
    for (const uintptr_t f : {rip, jz, jz2, jz3, park}) {  // the exe file's bytes, before any hook
        const auto* b = reinterpret_cast<const uint8_t*>(f);
        g_file[f] = std::vector<uint8_t>(b, b + 32);
    }
    const auto same_as_file = [&](uintptr_t f) {
        return !std::memcmp(reinterpret_cast<const void*>(f), g_file[f].data(), 32);
    };
    check(call_br(rip, 5) == 1005 && call_br(jz, 0) == 100 && call_br(jz, 7) == 8, "the functions before any hook");

    // ---- a RIP-relative load, brought as an absolute one ----
    static uint8_t load[13] = {0x48, 0xB8, 0, 0, 0, 0, 0, 0, 0, 0, 0x48, 0x8B, 0x00};  // mov rax, addr; mov rax, [rax]
    const uint64_t value_at = reinterpret_cast<uint64_t>(&g_brought_value);
    std::memcpy(load + 2, &value_at, 8);
    const auto o = ord(0, "t/brought");
    KilnHandle h_rip = 0, h_rip2 = 0;
    KilnResult r = A->raw_detour_ex(6, rip, &o, reinterpret_cast<void*>(&LB<0>::fn),
                                    reinterpret_cast<void**>(&LB<0>::orig), load, sizeof load, 7, &h_rip);
    take_order();
    check(r == KILN_OK && h_rip && call_br(rip, 5) == 1005 && take_order() == "a",
          "a RIP-relative load brought as an absolute one: the hook runs and the function answers as before",
          "rc " + std::to_string(r) + " " + why_refused());
    const auto* p = reinterpret_cast<const uint8_t*>(rip);
    check(p[0] == 0xE9 && p[5] == 0x90 && p[6] == 0x90 && why_refused().empty(),
          "a jump and nops over the 7 replaced bytes; a success leaves no refusal text");
    check(log_has("detour with test's own first instructions (13 byte(s) for the 7 replaced)"),
          "kiln.log says the mod brought them");
    json row = map_target(rip);
    check(row.is_object() && row["prologue"]["owner"] == "test" && row["prologue"]["bytes"] == 13 &&
              row["prologue"]["replaced"] == 7 && row["links"][0]["ownPrologue"] == "used",
          "hooks.json says so too", row.dump());

    // a second mod after it, then the two leave in turn
    const auto o2 = ord(10, "t/brought-second");
    r = A->raw_detour(4, rip, &o2, reinterpret_cast<void*>(&LB<1>::fn), reinterpret_cast<void**>(&LB<1>::orig), &h_rip2);
    take_order();
    check(r == KILN_OK && call_br(rip, 1) == 1001 && take_order() == "ba",
          "a second mod on the same place joins the chain; both run and the brought bytes still call on");
    A->revoke_owner(6);
    take_order();
    check(call_br(rip, 2) == 1002 && take_order() == "b", "the bringing mod leaves: the other stays and still calls on");
    check(A->revoke(h_rip2) == KILN_OK, "then the other");
    take_order();
    check(call_br(rip, 3) == 1003 && take_order().empty() && same_as_file(rip),
          "nobody left: the function answers as before, with its own bytes back");

    // ---- a reload: the same bytes again, then corrected ones ----
    KilnHandle h_again = 0;
    r = A->raw_detour_ex(6, rip, &o, reinterpret_cast<void*>(&LB<8>::fn), reinterpret_cast<void**>(&LB<8>::orig), load,
                         sizeof load, 7, &h_again);
    take_order();
    check(r == KILN_OK && call_br(rip, 5) == 1005 && take_order() == "i", "the same hook goes in again", why_refused());
    A->revoke_owner(6);
    static uint64_t other_value = 2000;
    static uint8_t load2[13];
    std::memcpy(load2, load, sizeof load2);
    const uint64_t other_at = reinterpret_cast<uint64_t>(&other_value);
    std::memcpy(load2 + 2, &other_at, 8);
    r = A->raw_detour_ex(6, rip, &o, reinterpret_cast<void*>(&LB<9>::fn), reinterpret_cast<void**>(&LB<9>::orig), load2,
                         sizeof load2, 7, &h_again);
    take_order();
    check(r == KILN_OK && call_br(rip, 5) == 2005 && take_order() == "j",
          "with other instructions, the new ones run and not the first ones", why_refused());
    A->revoke_owner(6);
    check(same_as_file(rip) && call_br(rip, 5) == 1005, "and they leave with it");

    // ---- a short jump, the second mod first ----
    static std::array<uint8_t, 40> code2;
    code2 = brought_for_jz(jz2);
    KilnHandle h_first = 0, h_ex = 0;
    r = A->raw_detour(4, jz2, &o2, reinterpret_cast<void*>(&LB<2>::fn), reinterpret_cast<void**>(&LB<2>::orig), &h_first);
    check(r == KILN_OK, "another mod's hook is there first");
    r = A->raw_detour_ex(6, jz2, &o, reinterpret_cast<void*>(&LB<3>::fn), reinterpret_cast<void**>(&LB<3>::orig),
                         code2.data(), code2.size(), 12, &h_ex);
    take_order();
    check(r == KILN_OK && call_br(jz2, 0) == 100 && call_br(jz2, 7) == 8 && take_order() == "cdcd",
          "on a target with a Kiln detour the hook joins the chain", why_refused());
    row = map_target(jz2);
    check(row.is_object() && !row.contains("prologue") && row["links"][1]["ownPrologue"] == "unused" &&
              log_has("its own first instructions are not used: the target has a detour already"),
          "and hooks.json and kiln.log say its bytes are not used", row.dump());
    check(A->revoke(h_first) == KILN_OK, "the first mod leaves first");
    take_order();
    check(call_br(jz2, 7) == 8 && take_order() == "d", "the brought one stays on the chain");
    A->revoke_owner(6);

    // another loader hooks over Kiln's detour: the brought bytes are not used there, so nothing is compared
    check(A->raw_detour(4, jz2, &o2, reinterpret_cast<void*>(&LB<2>::fn), reinterpret_cast<void**>(&LB<2>::orig), &h_first) ==
              KILN_OK, "the first mod's hook again");
    std::array<uint8_t, 14> ours{};
    std::memcpy(ours.data(), reinterpret_cast<const void*>(jz2), ours.size());
    const uint8_t theirs[5] = {0xE9, 0, 0, 0, 0};
    foreign_write(jz2, theirs, sizeof theirs);
    r = A->raw_detour_ex(6, jz2, &o, reinterpret_cast<void*>(&LB<3>::fn), reinterpret_cast<void**>(&LB<3>::orig),
                         code2.data(), code2.size(), 12, &h_ex);
    foreign_write(jz2, ours.data(), ours.size());
    take_order();
    check(r == KILN_OK && call_br(jz2, 7) == 8 && take_order() == "cd",
          "a hook joins a Kiln detour that another loader hooked over", why_refused());
    A->revoke_owner(4);
    A->revoke_owner(6);

    // ---- a short jump, the brought one first ----
    static std::array<uint8_t, 40> code;
    code = brought_for_jz(jz);
    KilnHandle h_jz = 0;
    r = A->raw_detour_ex(6, jz, &o, reinterpret_cast<void*>(&LB<4>::fn), reinterpret_cast<void**>(&LB<4>::orig),
                         code.data(), code.size(), 12, &h_jz);
    take_order();
    check(r == KILN_OK && call_br(jz, 0) == 100 && call_br(jz, 7) == 8 && take_order() == "ee",
          "a short jump rewritten by hand: both its ways work", why_refused());
    r = A->raw_detour(4, jz, &o2, reinterpret_cast<void*>(&LB<5>::fn), reinterpret_cast<void**>(&LB<5>::orig), nullptr);
    take_order();
    check(r == KILN_OK && call_br(jz, 0) == 100 && take_order() == "fe", "a second mod after it");
    A->revoke_owner(4);
    take_order();
    check(call_br(jz, 7) == 8 && take_order() == "e", "the second mod leaves");
    A->revoke_owner(6);
    take_order();
    check(call_br(jz, 0) == 100 && take_order().empty() && same_as_file(jz), "and the first: the function's own bytes are back");

    // ---- the last hook leaves while a call is inside it ----
    r = A->raw_detour_ex(6, jz, &o, reinterpret_cast<void*>(&leaves_inside), reinterpret_cast<void**>(&g_leaving_orig),
                         code.data(), code.size(), 12, &g_leaving);
    take_order();
    check(r == KILN_OK && call_br(jz, 0) == 100 && take_order() == "z" && same_as_file(jz),
          "a call inside the last hook ends right through the brought instructions, though the detour is gone", why_refused());
    check(call_br(jz, 7) == 8 && take_order().empty(), "the next call is the game's own");

    // ---- an ordinary hook where a brought one was ----
    r = A->raw_detour(4, jz, &o2, reinterpret_cast<void*>(&LB<10>::fn), reinterpret_cast<void**>(&LB<10>::orig), nullptr);
    take_order();
    row = map_target(jz);
    check(r == KILN_OK && call_br(jz, 7) == 8 && take_order() == "k" && row.is_object() && !row.contains("prologue"),
          "an ordinary hook goes in after it and runs nothing the gone mod brought", row.dump());
    A->revoke_owner(4);

    // ---- refusals: each says why, and nothing is written ----
    std::array<uint8_t, 40> code3 = brought_for_jz(jz3);
    const auto refuse = [&](const void* prologue, size_t len, size_t replaced) {
        KilnHandle h = 0;
        return A->raw_detour_ex(6, jz3, &o, reinterpret_cast<void*>(&LB<6>::fn), reinterpret_cast<void**>(&LB<6>::orig),
                                prologue, len, replaced, &h);
    };
    const auto bad = static_cast<KilnResult>(KILN_HOOKS_ERR_PROLOGUE);
    check(refuse(code3.data(), code3.size(), 6) == bad && why_refused().find("ends inside the instruction at +4") !=
              std::string::npos && same_as_file(jz3), "a length that splits an instruction", why_refused());
    check(refuse(code3.data(), code3.size(), 4) == bad && why_refused().find("must be 5 to 32") != std::string::npos,
          "fewer than 5 replaced bytes", why_refused());
    check(refuse(code3.data(), code3.size(), 33) == bad && why_refused().find("must be 5 to 32") != std::string::npos,
          "more than 32 replaced bytes", why_refused());
    check(refuse(code3.data(), 0, 12) == bad && why_refused().find("prologue_len is 0") != std::string::npos,
          "no brought bytes", why_refused());
    static uint8_t many[129] = {};
    check(refuse(many, sizeof many, 12) == bad && why_refused().find("prologue_len is 129") != std::string::npos,
          "too many brought bytes", why_refused());
    check(same_as_file(jz3), "none of those wrote a byte");

    const uint8_t jnz = 0x75;
    foreign_write(jz3 + 10, &jnz, 1);  // the jz is a jnz now, by someone who is not Kiln
    check(refuse(code3.data(), code3.size(), 12) == bad &&
              why_refused().find("not the game's: another mod or loader changed them (at +10") != std::string::npos &&
              *reinterpret_cast<const uint8_t*>(jz3 + 10) == jnz && *reinterpret_cast<const uint8_t*>(jz3) == 0x89,
          "changed bytes are refused and left as they are", why_refused());
    foreign_write(jz3 + 10, g_file[jz3].data() + 10, 1);

    KilnHandle patch = 0;
    check(A->patch(4, jz3 + 10, &jnz, 1, &patch) == KILN_OK, "a Kiln patch on the same bytes");
    check(refuse(code3.data(), code3.size(), 12) == bad && why_refused().find("a Kiln patch or detour") != std::string::npos &&
              why_refused().find("a patch of native:alpha is there") != std::string::npos,
          "is refused too, and says whose it is", why_refused());
    A->unpatch(patch);

    check(A->raw_detour_ex(6, jz3, &o, reinterpret_cast<void*>(&LB<6>::fn), nullptr, nullptr, 40, 12, nullptr) ==
              KILN_ERR_INVALID_ARGUMENT && why_refused() == "no instructions brought", "no pointer", why_refused());
    g_retired.insert(31);
    KilnHandle gone = 0;
    check(A->raw_detour_ex(31, jz3, &o, reinterpret_cast<void*>(&LB<6>::fn), nullptr, code3.data(), code3.size(), 12,
                           &gone) == KILN_ERR_REVOKED && why_refused() == "the owner is gone",
          "a revoked owner installs nothing", why_refused());
    check(same_as_file(jz3), "still nothing written");

    // a hook inside the replaced bytes of a brought target cannot go in
    check(refuse(code3.data(), code3.size(), 12) == KILN_OK && !same_as_file(jz3), "then nothing is in the way", why_refused());
    const KilnMidFn mid = +[](KilnRegisters*, void*) {};
    static const KilnHookOrder om = ord(0, "t/brought-inside");
    KilnHandle h_in = 0;
    check(A->mid2(4, jz3 + 4, &om, mid, nullptr, &h_in) == KILN_ERR_UNAVAILABLE &&
              log_has("is inside the first 12 bytes of rva 0x"),
          "a hook inside another mod's replaced bytes is refused and says whose they are");
    chain::check_foreign();
    check(!log_has("patched over Kiln's t/brought"), "a brought detour is not taken for someone else's patch");
    A->revoke_owner(6);
    check(same_as_file(jz3), "and its bytes leave with it");

    // ---- a thread stands in the bytes: nothing is written, a later try is ----
    g_exit_thread = reinterpret_cast<void*>(GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "ExitThread"));
    HANDLE th = park_thread(reinterpret_cast<void*>(park), 4, false, 41, false);
    check(th != nullptr, "a thread parked after the first instruction");
    if (th) {
        static std::array<uint8_t, 40> code4;
        code4 = brought_for_jz(park);
        KilnHandle h_park = 0;
        const auto ex = [&] {
            return A->raw_detour_ex(6, park, &o, reinterpret_cast<void*>(&LB<7>::fn),
                                    reinterpret_cast<void**>(&LB<7>::orig), code4.data(), code4.size(), 12, &h_park);
        };
        r = ex();
        check(r == static_cast<KilnResult>(KILN_HOOKS_ERR_UNCHECKED) && same_as_file(park) &&
                  why_refused().find("stood inside the bytes to replace") != std::string::npos,
              "refused while a thread stands in the replaced bytes", "rc " + std::to_string(r) + " " + why_refused());
        ResumeThread(th);
        DWORD code_out = 0;
        const bool done = WaitForSingleObject(th, kMustEndMs) == WAIT_OBJECT_0 && GetExitCodeThread(th, &code_out);
        check(done && code_out == 42, "that thread runs on in the untouched function", std::to_string(code_out));
        CloseHandle(th);
        take_order();
        check(ex() == KILN_OK && call_br(park, 7) == 8 && take_order() == "h", "and the next try is written",
              why_refused());
        A->revoke_owner(6);
    }
    take_order();
}

// ---------------------------------------------------------------------------------------------------------------------
// Patch groups: several places switched together.
extern "C" {
int game_group_a(int);       // mov eax, 1; ret
int game_group_b(int);       // nop; mov eax, 10; ret      (a thread can stand between the two)
int game_group_e(int);       // mov eax, 5; ret
int game_group_c(int);       // nop; lea eax, [rcx + 1]; ret
int game_group_hooked(int);  // GAME_ASM: x + 1
}
__asm__(".intel_syntax noprefix\n.section .game,\"xr\"\n.balign 32, 0xCC\n"
        ".globl game_group_a\n.def game_group_a; .scl 2; .type 32; .endef\ngame_group_a:\n  mov eax, 1\n  ret\n.balign 32, 0xCC\n"
        ".globl game_group_b\n.def game_group_b; .scl 2; .type 32; .endef\ngame_group_b:\n  nop\n  mov eax, 10\n  ret\n.balign 32, 0xCC\n"
        ".globl game_group_e\n.def game_group_e; .scl 2; .type 32; .endef\ngame_group_e:\n  mov eax, 5\n  ret\n.balign 32, 0xCC\n"
        ".globl game_group_c\n.def game_group_c; .scl 2; .type 32; .endef\ngame_group_c:\n  nop\n  lea eax, [rcx + 1]\n  ret\n"
        ".balign 32, 0xCC\n" GAME_ASM(game_group_hooked) ".text\n");

KilnPatchItem place(uintptr_t at, const uint8_t* bytes, size_t n, const uint8_t* expected = nullptr) {
    return KilnPatchItem{sizeof(KilnPatchItem), 0, at, bytes, n, expected};
}
bool wait_state(KilnHandle group, uint32_t want) {
    for (int i = 0; i < 10000; ++i) {
        if (A->group_state(group) == want) return true;
        Sleep(1);
    }
    return false;
}
json map_groups() {
    const json map = json::parse(chain::map_text({}, "test"), nullptr, false);
    return map.is_object() && map.contains("patchGroups") ? map["patchGroups"] : json::array();
}

void test_patch_groups() {
    std::puts("-- patch groups: several places switched together, all or none");
    static const uint8_t a2[] = {0xB8, 2, 0, 0, 0};                // mov eax, 2
    static const uint8_t b20[] = {0x90, 0xB8, 20, 0, 0, 0};        // nop; mov eax, 20
    static const uint8_t e6[] = {0xB8, 6, 0, 0, 0};                // mov eax, 6
    static const uint8_t c100[] = {0x90, 0x8D, 0x41, 100};         // nop; lea eax, [rcx + 100]
    const auto a = reinterpret_cast<uintptr_t>(&game_group_a), b = reinterpret_cast<uintptr_t>(&game_group_b),
               e = reinterpret_cast<uintptr_t>(&game_group_e), c = reinterpret_cast<uintptr_t>(&game_group_c),
               hooked = reinterpret_cast<uintptr_t>(&game_group_hooked);
    const auto byte_at = [](uintptr_t at) { return *reinterpret_cast<const volatile uint8_t*>(at); };
    for (const uintptr_t f : {a, b, e, c, hooked}) {  // the exe file's bytes, before any write
        const auto* at = reinterpret_cast<const uint8_t*>(f);
        g_file[f] = std::vector<uint8_t>(at, at + 32);
    }
    const size_t turned = log_count("stood still for");
    check(game_group_a(0) == 1 && game_group_b(0) == 10 && game_group_e(0) == 5 && game_group_c(41) == 42,
          "the functions before any group");
    check(!json::parse(chain::map_text({}, "test"), nullptr, false).contains("patchGroups"),
          "nobody has a group: hooks.json has no patchGroups section");

    const KilnPatchItem ab[] = {place(b, b20, sizeof b20), place(a, a2, sizeof a2)};  // any order
    KilnHandle g = 0;
    check(A->patch_group(6, ab, 2, &g) == KILN_OK && g && A->group_state(g) == KILN_PATCH_GROUP_OFF &&
              game_group_a(0) == 1 && game_group_b(0) == 10 && log_count("stood still for") == turned,
          "a group is made off: nothing is written and no thread is stopped", why_refused());
    check(A->group_set(g, 1) == KILN_OK && wait_state(g, KILN_PATCH_GROUP_ON) && game_group_a(0) == 2 &&
              game_group_b(0) == 20, "turned on: every place", why_refused());
    json groups = map_groups();
    check(groups.size() == 1 && groups[0]["owner"] == "test" && groups[0]["state"] == "on" && groups[0]["places"].size() == 2,
          "hooks.json lists the group", groups.dump());
    uint32_t state = 99;
    uint64_t generation = 0;
    check(A->code_state(a, 5, &state, &generation) == KILN_OK && state == KILN_CODE_MANAGED,
          "code_state calls the written places Kiln's", std::to_string(state));
    check(A->group_set(g, 0) == KILN_OK && wait_state(g, KILN_PATCH_GROUP_OFF) && game_group_a(0) == 1 &&
              game_group_b(0) == 10, "turned off: the old bytes");
    check(A->code_state(a, 5, &state, &generation) == KILN_OK && state == KILN_CODE_ORIGINAL, "and original again",
          std::to_string(state));

    // ---- who has a place ----
    KilnHandle other = 0, patch = 0;
    kiln::hooks::suspend_owner(6);
    check(A->patch(4, a, a2, sizeof a2, &patch) == KILN_ERR_UNAVAILABLE,
          "another owner cannot take paused patch group bytes during a reload");
    if (patch) A->unpatch(patch);
    kiln::hooks::resume_owner(6);
    check(A->patch(6, e, e6, sizeof e6, &patch) == KILN_OK, "single patch before suspension");
    kiln::hooks::suspend_owner(6);
    KilnHandle conflicting = 0;
    check(A->patch(4, e, e6, sizeof e6, &conflicting) == KILN_ERR_UNAVAILABLE,
          "another owner cannot take paused single patch bytes during a reload");
    if (conflicting) A->unpatch(conflicting);
    KilnHandle candidate = 0, candidate_group = 0;
    check(kiln::hooks::allow_replacement(6, 5) && A->patch(5, e, e6, sizeof e6, &candidate) == KILN_OK &&
              A->patch_group(5, ab, 2, &candidate_group) == KILN_OK,
          "the candidate can use the old generation's single patch and group");
    check(A->group_set(candidate_group, 1) == KILN_OK &&
              A->group_state(candidate_group) == KILN_PATCH_GROUP_WAITING_ON && game_group_a(0) == 1,
          "a candidate group cannot put a thread into rollback bytes during init");
    if (candidate) A->unpatch(candidate);
    if (candidate_group) A->unpatch(candidate_group);
    kiln::hooks::resume_owner(6);
    check(game_group_e(0) == 6 && A->unpatch(patch) == KILN_OK && game_group_e(0) == 5,
          "rollback restores the single patch and its handle");
    const KilnPatchItem just_e[] = {place(e, e6, sizeof e6)};
    KilnHandle commit_group = 0;
    check(A->patch(5, e, e6, sizeof e6, &patch) == KILN_OK, "single patch before a successful replacement");
    kiln::hooks::suspend_owner(5);
    check(kiln::hooks::allow_replacement(5, 4) && A->patch_group(4, just_e, 1, &commit_group) == KILN_OK &&
              A->group_set(commit_group, 1) == KILN_OK && game_group_e(0) == 5,
          "replacement group waits while a single patch could still be restored");
    kiln::hooks::commit_suspended_owner(5);
    check(wait_state(commit_group, KILN_PATCH_GROUP_ON) && game_group_e(0) == 6 &&
              A->unpatch(commit_group) == KILN_OK && wait_state(commit_group, KILN_PATCH_GROUP_NONE),
          "a replacement group can switch on after commit and turn off again");
    const KilnPatchItem in_b[] = {place(b + 1, b20 + 1, 5)};
    check(A->patch_group(4, in_b, 1, &other) == KILN_ERR_UNAVAILABLE &&
              why_refused().find("already in a patch group of test") != std::string::npos,
          "a second group on a place is told who has it", why_refused());
    check(A->patch(4, a, a2, sizeof a2, &patch) == KILN_ERR_UNAVAILABLE &&
              why_refused().find("a patch group of test") != std::string::npos && game_group_a(0) == 1,
          "a single patch on a group's place is refused, off or on", why_refused());
    static int (*cont)(int) = nullptr;
    static auto pass_on = +[](int x) { return cont(x); };
    const auto o = ord(0, "t/group-hook");
    check(A->raw_detour(4, a, &o, reinterpret_cast<void*>(pass_on), reinterpret_cast<void**>(&cont), nullptr) ==
              KILN_ERR_UNAVAILABLE && log_has("a patch group of test holds"),
          "a hook over a group's place is refused too");

    check(A->patch(4, e, e6, sizeof e6, &patch) == KILN_OK, "a single patch elsewhere");
    const KilnPatchItem ce[] = {place(c, c100, sizeof c100), place(e, e6, sizeof e6)};
    check(A->patch_group(6, ce, 2, &other) == KILN_ERR_UNAVAILABLE &&
              why_refused().find("already patched by native:alpha") != std::string::npos,
          "a group over a single patch is told who has it", why_refused());
    A->unpatch(patch);
    check(A->patch(4, c, c100, sizeof c100, &patch) == KILN_OK && A->unpatch(patch) == KILN_OK,
          "and the refused group holds none of its other places");

    check(A->raw_detour(4, hooked, &o, reinterpret_cast<void*>(pass_on), reinterpret_cast<void**>(&cont), nullptr) ==
              KILN_OK, "a hooked function");
    const KilnPatchItem on_hook[] = {place(e, e6, sizeof e6), place(hooked, a2, 1)};
    check(A->patch_group(6, on_hook, 2, &other) == KILN_ERR_UNAVAILABLE &&
              why_refused().find("a Kiln hook is on") != std::string::npos &&
              why_refused().find("native:alpha") != std::string::npos,
          "a group over a hook is told whose it is", why_refused());

    // ---- a detour no mod uses any more is no dead end ----
    A->revoke_owner(4);
    const auto own_bytes = [](uintptr_t f) {
        return !std::memcmp(reinterpret_cast<const void*>(f), g_file[f].data(), 32);
    };
    check(!own_bytes(hooked) && game_group_hooked(1) == 2, "an ordinary detour stays when its last hook goes");
    static const uint8_t h100[] = {0x89, 0xC8, 0x83, 0xC0, 100, 0xC3};  // mov eax, ecx; add eax, 100; ret
    const KilnPatchItem over_idle[] = {place(hooked, h100, sizeof h100, g_file[hooked].data())};
    KilnHandle idle = 0;
    check(A->patch_group(6, over_idle, 1, &idle) == KILN_OK && own_bytes(hooked) && game_group_hooked(1) == 2,
          "a group over it is made: the game's own bytes go back first", why_refused());
    check(A->group_set(idle, 1) == KILN_OK && wait_state(idle, KILN_PATCH_GROUP_ON) && game_group_hooked(1) == 101,
          "and it can be turned on", why_refused());
    static int seen = 0;
    static auto count_on = +[](int x) { return ++seen, cont(x); };
    check(A->raw_detour(4, hooked, &o, reinterpret_cast<void*>(count_on), reinterpret_cast<void**>(&cont), nullptr) ==
              KILN_ERR_UNAVAILABLE && game_group_hooked(1) == 101 && seen == 0,
          "a hook does not go back in while the group has the place");
    check(A->unpatch(idle) == KILN_OK && game_group_hooked(1) == 2, "the group ends");
    check(A->raw_detour(4, hooked, &o, reinterpret_cast<void*>(count_on), reinterpret_cast<void**>(&cont), nullptr) ==
              KILN_OK && game_group_hooked(1) == 2 && seen == 1, "then the hook goes in again");
    A->revoke_owner(4);

    const uint8_t not_there[] = {0x11, 0x22, 0x33, 0x44};
    const KilnPatchItem expects[] = {place(c, c100, sizeof c100, not_there)};
    check(A->patch_group(6, expects, 1, &other) == KILN_ERR_UNAVAILABLE &&
              why_refused().find("not what the place expects") != std::string::npos,
          "expected bytes that differ refuse the group", why_refused());
    const KilnPatchItem twice[] = {place(c, c100, 4), place(c + 3, c100, 1)};
    check(A->patch_group(6, twice, 2, &other) == KILN_ERR_INVALID_ARGUMENT &&
              why_refused().find("overlap") != std::string::npos, "two places of one group may not overlap", why_refused());
    check(A->patch_group(6, ce, 0, &other) == KILN_ERR_INVALID_ARGUMENT && !why_refused().empty(), "no places");
    const KilnPatchItem bad_item[] = {place(e, e6, sizeof e6), place(c, nullptr, 4)};
    check(A->patch_group(6, bad_item, 2, &other) == KILN_ERR_INVALID_ARGUMENT && game_group_e(0) == 5 &&
              why_refused().find("place 1") != std::string::npos, "a bad item refuses the whole group and names it",
          why_refused());

    // ---- the memory changed since the group was made ----
    const uint8_t eleven = 11;
    foreign_write(b + 2, &eleven, 1);
    check(A->group_set(g, 1) == KILN_ERR_UNAVAILABLE && A->group_state(g) == KILN_PATCH_GROUP_OFF && game_group_a(0) == 1 &&
              game_group_b(0) == 11 && why_refused().find("no longer what it was") != std::string::npos,
          "changed bytes: the group stays off and no place is written", why_refused());
    const uint8_t ten = 10;
    foreign_write(b + 2, &ten, 1);

    // ---- a thread stands in the last place ----
    g_exit_thread = reinterpret_cast<void*>(GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "ExitThread"));
    KilnHandle gce = 0;
    check(A->patch_group(6, ce, 2, &gce) == KILN_OK, "a group of two places");
    HANDLE th = park_thread(reinterpret_cast<void*>(c), 1, false, 41, false);
    check(th != nullptr, "a thread parked inside the second place");
    if (!th) return;
    check(A->group_set(gce, 1) == KILN_OK && A->group_state(gce) == KILN_PATCH_GROUP_WAITING_ON && game_group_e(0) == 5 &&
              byte_at(c + 3) == 1, "it waits, and neither place is written", std::to_string(A->group_state(gce)));
    DWORD exit_code = 0;
    // Another group's first, quick tries are not this one's: its own come further and further apart (the 20th, which is
    // logged, after about 6 s), so many switches elsewhere do not stop the game's threads more often for it.
    HANDLE in_other = park_thread(reinterpret_cast<void*>(b), 1, false, 0, false);
    check(in_other != nullptr, "a thread parked inside a place of the other group");
    if (in_other) {
        const size_t long_waits = log_count("still waits to be turned");
        for (int i = 0; i < 40; ++i) {
            A->group_set(g, i % 2 == 0 ? 1 : 0);
            Sleep(10);
        }
        check(log_count("still waits to be turned") == long_waits && A->group_state(g) == KILN_PATCH_GROUP_OFF &&
                  A->group_state(gce) == KILN_PATCH_GROUP_WAITING_ON && game_group_a(0) == 1,
              "each waiting group keeps its own pace");
        ResumeThread(in_other);
        check(WaitForSingleObject(in_other, kMustEndMs) == WAIT_OBJECT_0 && GetExitCodeThread(in_other, &exit_code) && exit_code == 10,
              "that thread runs on in the old code", std::to_string(exit_code));
        CloseHandle(in_other);
    }
    ResumeThread(th);
    check(WaitForSingleObject(th, kMustEndMs) == WAIT_OBJECT_0 && GetExitCodeThread(th, &exit_code) && exit_code == 42,
          "the thread runs on in the old code", std::to_string(exit_code));
    CloseHandle(th);
    check(wait_state(gce, KILN_PATCH_GROUP_ON) && game_group_e(0) == 6 && game_group_c(41) == 141,
          "then Kiln writes both by itself");

    // ---- the owner goes while the group waits to be turned off ----
    th = park_thread(reinterpret_cast<void*>(c), 1, false, 41, false);
    check(th != nullptr, "a thread parked inside the patched place");
    if (!th) return;
    check(A->group_set(gce, 0) == KILN_OK && A->group_state(gce) == KILN_PATCH_GROUP_WAITING_OFF, "asked off: it waits");
    check(A->revoke_owner(6) == KILN_OK && A->group_state(gce) == KILN_PATCH_GROUP_WAITING_OFF &&
              A->group_state(g) == KILN_PATCH_GROUP_NONE && game_group_e(0) == 6,
          "the owner goes: the call does not wait, nothing is half put back, and the state says so");
    check(A->group_set(gce, 1) == KILN_ERR_NOT_FOUND, "nobody switches it any more");
    groups = map_groups();
    check(groups.size() == 1 && groups[0]["state"] == "restoring", "hooks.json says it is being put back", groups.dump());
    check(A->patch(4, e, e6, sizeof e6, &patch) == KILN_ERR_UNAVAILABLE, "its places stay held until then");
    check(A->patch_group(6, ce, 2, &other) == KILN_ERR_UNAVAILABLE &&
              why_refused().find("still being put back for a removed patch group of test") != std::string::npos,
          "the same group made again too early is told to try again", why_refused());
    ResumeThread(th);
    check(WaitForSingleObject(th, kMustEndMs) == WAIT_OBJECT_0 && GetExitCodeThread(th, &exit_code) && exit_code == 141,
          "the thread runs on in the patched code", std::to_string(exit_code));
    CloseHandle(th);
    bool back = false;
    for (int i = 0; i < 10000 && !back; ++i, Sleep(1)) back = map_groups().empty();
    check(back && game_group_e(0) == 5 && game_group_c(41) == 42, "then both places are the game's again");
    check(A->group_state(gce) == KILN_PATCH_GROUP_NONE, "and the group is gone");
    check(A->patch(4, e, e6, sizeof e6, &patch) == KILN_OK && A->unpatch(patch) == KILN_OK, "and free");
    check(A->patch_group(6, ce, 2, &other) == KILN_OK && A->unpatch(other) == KILN_OK, "for the same group too", why_refused());

    // ---- somebody else changes a place while the group is on, and memory outside the exe goes away ----
    auto* page = static_cast<uint8_t*>(VirtualAlloc(nullptr, 4096, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
    const KilnPatchItem outside[] = {place(a, a2, sizeof a2), place(reinterpret_cast<uintptr_t>(page), e6, sizeof e6)};
    KilnHandle gone = 0;
    check(page && A->patch_group(6, outside, 2, &gone) == KILN_OK && A->group_set(gone, 1) == KILN_OK &&
              wait_state(gone, KILN_PATCH_GROUP_ON) && game_group_a(0) == 2 && page[1] == 6,
          "a group with a place in memory a mod allocated", why_refused());
    foreign_write(a + 1, &eleven, 1);
    VirtualFree(page, 0, MEM_RELEASE);
    check(A->group_set(gone, 0) == KILN_OK && wait_state(gone, KILN_PATCH_GROUP_OFF) && game_group_a(0) == 1 &&
              log_has("somebody else changed 2 of its places"),
          "turned off: the game's code is its own again, and the memory that is gone does not hold it up");
    check(A->group_set(gone, 1) == KILN_ERR_UNAVAILABLE && A->group_state(gone) == KILN_PATCH_GROUP_OFF &&
              game_group_a(0) == 1, "it cannot be turned on again without all its places", why_refused());
    check(A->unpatch(gone) == KILN_OK, "and ends");

    // ---- 1000 switches while two threads run through the places ----
    KilnHandle churn = 0;
    check(A->patch_group(6, ab, 2, &churn) == KILN_OK, "a group for the churn");
    std::atomic<bool> stop{false};
    std::atomic<int> wrong{0};
    std::atomic<uint64_t> calls{0};
    const auto run = [&] {
        while (!stop.load(std::memory_order_relaxed)) {
            const int x = game_group_a(0), y = game_group_b(0);
            if ((x != 1 && x != 2) || (y != 10 && y != 20)) ++wrong;
            ++calls;
        }
    };
    std::thread t1(run), t2(run);
    int switched = 0, mixed = 0;
    for (int i = 0; i < 1000; ++i) {
        const uint32_t on = i % 2 == 0 ? 1 : 0;
        if (A->group_set(churn, on) != KILN_OK || !wait_state(churn, on ? KILN_PATCH_GROUP_ON : KILN_PATCH_GROUP_OFF)) break;
        ++switched;
        // once it says so, both places are in that state
        if (byte_at(a + 1) != (on ? 2 : 1) || byte_at(b + 2) != (on ? 20 : 10)) ++mixed;
    }
    stop = true;
    t1.join();
    t2.join();
    check(switched == 1000 && mixed == 0 && wrong == 0 && calls > 0,
          "1000 switches under two running threads: every place each time, and no call saw anything else",
          std::to_string(switched) + " switches, " + std::to_string(mixed) + " half done, " + std::to_string(wrong.load()) +
              " wrong results in " + std::to_string(calls.load()) + " calls");
    check(A->unpatch(churn) == KILN_OK && A->group_state(churn) == KILN_PATCH_GROUP_NONE && game_group_a(0) == 1 &&
              game_group_b(0) == 10, "unpatch ends a group and puts the bytes back");
    check(A->unpatch(churn) == KILN_ERR_NOT_FOUND && A->group_set(churn, 1) == KILN_ERR_NOT_FOUND &&
              why_refused() == "there is no such patch group", "and it is gone", why_refused());
    A->revoke_owner(4);
    take_order();
}

// The switch is tried again and again, without a pause, from the moment a thread that stood in a place goes on. Whenever
// the try comes, the thread runs the code it stood in to its end: the bytes never change under it.
void test_group_switch_as_a_thread_goes_on() {
    std::puts("-- a patch group is switched just as a thread that stood in its place goes on");
    static const uint8_t c100[] = {0x90, 0x8D, 0x41, 100};  // nop; lea eax, [rcx + 100]
    const auto c = reinterpret_cast<uintptr_t>(&game_group_c);
    g_exit_thread = reinterpret_cast<void*>(GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "ExitThread"));
    const KilnPatchItem item[] = {place(c, c100, sizeof c100)};
    KilnHandle g = 0;
    check(A->patch_group(6, item, 1, &g) == KILN_OK, "a group of one place", why_refused());
    constexpr int kRounds = 300;
    int rounds = 0, waited = 0, wrong = 0;
    DWORD last_wrong = 0;
    for (int i = 0; i < kRounds; ++i) {
        if (A->group_set(g, 1) != KILN_OK || !wait_state(g, KILN_PATCH_GROUP_ON)) break;
        HANDLE th = park_thread(reinterpret_cast<void*>(c), 1, false, 41, false);
        if (!th) break;
        A->group_set(g, 0);
        waited += A->group_state(g) == KILN_PATCH_GROUP_WAITING_OFF;
        ResumeThread(th);
        // "on" and "off" again is a new try at once; the timer's next one could be too late for this moment
        for (int n = 0; n < 100000 && A->group_state(g) != KILN_PATCH_GROUP_OFF; ++n) A->group_set(g, 1), A->group_set(g, 0);
        DWORD code = 0;
        const bool done = WaitForSingleObject(th, kMustEndMs) == WAIT_OBJECT_0 && GetExitCodeThread(th, &code);
        CloseHandle(th);
        if (!done || code != 141) ++wrong, last_wrong = code;
        if (!wait_state(g, KILN_PATCH_GROUP_OFF) || game_group_c(41) != 42) break;
        ++rounds;
    }
    check(rounds == kRounds && waited == kRounds && wrong == 0,
          "300 times: it waits for the thread, the thread runs on in the patched code, then the bytes are the game's",
          std::to_string(rounds) + " rounds, " + std::to_string(waited) + " waited, " + std::to_string(wrong) +
              " threads ran other code (the last one gave " + std::to_string(last_wrong) + ")");
    check(A->unpatch(g) == KILN_OK && game_group_c(41) == 42, "and the group ends");
}

// ---- wrapped calls (chain::install_call; kiln.gate.functions wrap_call) ----
using WcFn = int (*)(int);
struct WcSite {
    uintptr_t call, callee;
    int (*run)(int);
};
WcFn g_wc_a = nullptr, g_wc_b = nullptr, g_wc_c = nullptr, g_wc_p[3] = {};
std::atomic<uintptr_t> g_wc_ret{0}, g_wc_ret_ab{0};
int wc_a(int x) {
    g_wc_ret_ab = reinterpret_cast<uintptr_t>(_ReturnAddress());
    ran('A');
    return g_wc_a(x);
}
int wc_b(int x) {
    g_wc_ret_ab = reinterpret_cast<uintptr_t>(_ReturnAddress());
    ran('B');
    return g_wc_b(x);
}
int wc_c(int x) {
    g_wc_ret = reinterpret_cast<uintptr_t>(_ReturnAddress());
    ran('C');
    return g_wc_c(x + 10);  // the chain passes what a wrapper gives on
}
template <int N>
int wc_pass(int x) { return g_wc_p[N](x); }
std::vector<uint8_t> wc_bytes(uintptr_t at) {
    const auto* p = reinterpret_cast<const uint8_t*>(at);
    return {p, p + 5};
}
KilnResult wc_wrap(KilnOwner owner, const WcSite& site, int prio, const char* label, WcFn fn, WcFn* original,
                   KilnHandle* h, std::string* why = nullptr) {
    chain::Order o;
    o.priority = prio;
    o.label = label;
    return chain::install_call(owner, site.call, site.callee, o, reinterpret_cast<void*>(fn),
                               reinterpret_cast<void**>(original), h, why);
}
bool wc_map_has_calls() { return json::parse(chain::map_text({}, "test"), nullptr, false).contains("calls"); }
WcFn g_wc_hook_next = nullptr;
int wc_callee_hook(int x) { ran('H'); return g_wc_hook_next(x); }
KilnHandle g_wc_self = 0;
WcFn g_wc_self_next = nullptr;
int wc_self_revoke(int x) {
    ran('S');
    A->revoke(g_wc_self);  // from inside its own call: no wait, and the continuation still goes on
    return g_wc_self_next(x);
}

void test_wrapped_calls() {
    std::puts("-- wrapped calls: one call of the game led to a chain of wrappers that ends at the callee");
    const auto at = [](auto f) { return reinterpret_cast<uintptr_t>(f); };
#define WC_SITE(n) WcSite{at(game_asm_wc##n##_call), at(&game_asm_wc##n##_callee), &game_asm_wc##n}
    const WcSite s1 = WC_SITE(1), s2 = WC_SITE(2), s3 = WC_SITE(3), s4 = WC_SITE(4), s5 = WC_SITE(5);
#undef WC_SITE
    for (const WcSite& s : {s1, s2, s3, s4, s5}) {  // the exe file's bytes, before any hook
        const auto* from = reinterpret_cast<const uint8_t*>(s.call);
        g_file[s.call] = std::vector<uint8_t>(from, from + 32);
        snapshot_file(reinterpret_cast<const void*>(s.callee));
    }
    const std::vector<uint8_t> file1 = wc_bytes(s1.call);

    // ---- nobody wraps: nothing is written, nothing is listed ----
    check(chain::call_blocker(s1.call, s1.callee).empty() && wc_bytes(s1.call) == file1 && chain::wrapped_calls().empty() &&
              !wc_map_has_calls() && s1.run(1) == 102,
          "nobody wraps: the call's bytes are the file's and nothing is listed", chain::call_blocker(s1.call, s1.callee));

    // ---- the wrong place, the wrong callee ----
    std::string why;
    KilnHandle h = 0;
    WcFn untouched = &wc_pass<0>;
    check(wc_wrap(4, {s1.call, s2.callee, s1.run}, 0, "t/wc-target", &wc_a, &untouched, &h, &why) == KILN_ERR_UNAVAILABLE &&
              why.find("no call to that function") != std::string::npos && untouched == &wc_pass<0> &&
              wc_bytes(s1.call) == file1,
          "a call that goes somewhere else than named is refused, nothing written", why);
    check(wc_wrap(4, {s1.call + 1, s1.callee, s1.run}, 0, "t/wc-byte", &wc_a, &untouched, &h, &why) == KILN_ERR_UNAVAILABLE &&
              wc_bytes(s1.call) == file1,
          "a place that is no call is refused", why);

    // ---- three owners in order ----
    KilnHandle ha = 0, hb = 0, hc = 0;
    check(wc_wrap(4, s1, 10, "t/wc-a", &wc_a, &g_wc_a, &ha, &why) == KILN_OK &&
              wc_wrap(5, s1, 0, "t/wc-b", &wc_b, &g_wc_b, &hb, &why) == KILN_OK &&
              wc_wrap(6, s1, 20, "t/wc-c", &wc_c, &g_wc_c, &hc, &why) == KILN_OK,
          "three owners wrap one call", why);
    take_order();
    const int three = s1.run(1);
    check(three == 112 && take_order() == "CAB", "they run by priority, and each one's argument goes to the next",
          std::to_string(three));
    check(g_wc_ret.load() == s1.call + 5, "a wrapper's return address is the game's, right after its call");
    check(wc_bytes(s1.call) != file1 && *reinterpret_cast<const uint8_t*>(s1.call) == 0xE8 &&
              chain::call_chain_of(s1.call) == std::vector<KilnHandle>{hc, ha, hb} && wc_map_has_calls(),
          "the call is still a call, to the chain; hooks.json lists it");
    KilnHandle patch = 0;
    const uint8_t nops[5] = {0x90, 0x90, 0x90, 0x90, 0x90};
    check(A->patch(4, s1.call, nops, sizeof nops, &patch) == KILN_ERR_UNAVAILABLE &&
              why_refused().find("is wrapped by") != std::string::npos,
          "a patch over a wrapped call is refused", why_refused());
    KilnHandle group = 0;
    const KilnPatchItem over_call[] = {place(s1.call, nops, sizeof nops)};
    check(A->patch_group(4, over_call, 1, &group) == KILN_ERR_UNAVAILABLE &&
              why_refused().find("is wrapped by") != std::string::npos,
          "and a patch group", why_refused());
    // the same fn again: one link, at its new place
    check(wc_wrap(5, s1, 30, "t/wc-b", &wc_b, &g_wc_b, &hb, &why) == KILN_OK && chain::call_chain_of(s1.call).size() == 3,
          "the same function again replaces its link", why);
    take_order();
    s1.run(1);
    check(take_order() == "BCA", "at its new priority");

    // ---- removal in any order; the last one gives the call back ----
    A->revoke(hc);
    take_order();
    check(s1.run(1) == 102 && take_order() == "BA", "the middle one removed");
    A->revoke(hb);
    take_order();
    check(s1.run(1) == 102 && take_order() == "A" && wc_bytes(s1.call) != file1, "the head removed");
    chain::suspend_owner(4);
    chain::sweep();
    check(s1.run(1) == 102 && take_order().empty() && wc_bytes(s1.call) != file1,
          "a sweep while paused leaves the wrapped call available for rollback");
    chain::resume_owner(4);
    check(s1.run(1) == 102 && take_order() == "A", "after sweep and rollback the old wrapper runs again");
    A->revoke(ha);
    take_order();
    check(s1.run(1) == 102 && take_order().empty() && wc_bytes(s1.call) == file1 && chain::wrapped_calls().empty() &&
              !wc_map_has_calls(),
          "the last one removed: the file's bytes are back and nothing is listed");
    check(A->patch(4, s1.call, nops, sizeof nops, &patch) == KILN_OK && A->unpatch(patch) == KILN_OK,
          "a patch is taken there again", why_refused());

    // ---- a wrapper that removes itself inside its own call ----
    check(wc_wrap(6, s1, 0, "t/wc-self", &wc_self_revoke, &g_wc_self_next, &g_wc_self, &why) == KILN_OK, "wrap", why);
    take_order();
    check(s1.run(1) == 102 && take_order() == "S" && s1.run(1) == 102 && take_order().empty() && wc_bytes(s1.call) == file1,
          "it removes itself mid-call, the call still ends in the game's function, and the bytes come back");

    // ---- hooks on the callee still run ----
    const auto oh = ord(0, "t/wc-callee");
    KilnHandle hh = 0;
    check(A->raw_detour(6, s2.callee, &oh, reinterpret_cast<void*>(&wc_callee_hook),
                        reinterpret_cast<void**>(&g_wc_hook_next), &hh) == KILN_OK &&
              wc_wrap(4, s2, 0, "t/wc-a2", &wc_a, &g_wc_a, &ha, &why) == KILN_OK,
          "a hook on the callee and a wrapper on the call", why);
    take_order();
    check(s2.run(1) == 102 && take_order() == "AH", "the wrapper calls on and the callee's hook runs");
    A->revoke(ha);
    A->revoke(hh);

    // ---- a hook on the same five bytes, first ----
    static auto tap = +[](KilnRegisters*, void*) { ran('t'); };
    const auto ot = ord(0, "t/wc-tap");
    KilnHandle ht = 0;
    check(A->mid2(6, s3.call, &ot, tap, nullptr, &ht) == KILN_OK, "Kiln's hook on the call first");
    const std::vector<uint8_t> hooked_bytes = wc_bytes(s3.call);
    check(wc_wrap(4, s3, 0, "t/wc-a3", &wc_a, &g_wc_a, &ha, &why) == KILN_OK && wc_bytes(s3.call) == hooked_bytes,
          "then a wrapper: the hook's bytes stay", why);
    take_order();
    check(s3.run(1) == 102 && take_order() == "tA", "both run");
    check(g_wc_ret_ab.load() == s3.call + 5, "and the wrapper still returns into the game, not into Kiln's hook");
    A->revoke(ha);
    take_order();
    check(s3.run(1) == 102 && take_order() == "t", "the wrapper removed: the hook runs as before");
    check(wc_wrap(5, s3, 0, "t/wc-b3", &wc_b, &g_wc_b, &hb, &why) == KILN_OK, "wrapped again", why);
    A->revoke(ht);
    take_order();
    check(s3.run(1) == 102 && take_order() == "B", "the hook removed: the wrapper stays");
    A->revoke(hb);
    check(s3.run(1) == 102 && take_order().empty(), "both removed");
    // the hook nobody uses any more stays while the call under it is wrapped: the wrapper is reached through it
    KilnHandle group3 = 0;
    const KilnPatchItem over3[] = {place(s3.call, nops, sizeof nops)};
    check(wc_wrap(5, s3, 0, "t/wc-b3", &wc_b, &g_wc_b, &hb, &why) == KILN_OK, "wrapped once more", why);
    take_order();
    check(A->patch_group(4, over3, 1, &group3) == KILN_ERR_UNAVAILABLE &&
              why_refused().find("is wrapped by") != std::string::npos && s3.run(1) == 102 && take_order() == "B",
          "a patch group does not take that hook off", why_refused());
    A->revoke(hb);

    // ---- a hook on the same five bytes, second ----
    check(wc_wrap(4, s4, 0, "t/wc-a4", &wc_a, &g_wc_a, &ha, &why) == KILN_OK, "a wrapper first", why);
    check(A->mid2(6, s4.call, &ot, tap, nullptr, &ht) == KILN_OK, "then Kiln's hook on the call");
    take_order();
    check(s4.run(1) == 102 && take_order() == "tA", "both run");
    check(g_wc_ret_ab.load() == s4.call + 5, "and the wrapper returns into the game here too");
    A->revoke(ha);
    take_order();
    check(s4.run(1) == 102 && take_order() == "t", "the wrapper removed: the hook's copy of the call reaches the callee");
    check(wc_wrap(5, s4, 0, "t/wc-b4", &wc_b, &g_wc_b, &hb, &why) == KILN_OK, "wrapped again under the hook", why);
    take_order();
    check(s4.run(1) == 102 && take_order() == "tB" && g_wc_ret_ab.load() == s4.call + 5, "both run");
    A->revoke(ht);
    A->revoke(hb);
    take_order();
    check(s4.run(1) == 102 && take_order().empty(), "both removed");
    // the hook was placed over the changed call and neither has a user now: a patch group there puts the game's call back
    KilnHandle group4 = 0;
    const std::vector<uint8_t> file4(g_file[s4.call].begin(), g_file[s4.call].begin() + 5);
    const KilnPatchItem over4[] = {place(s4.call, nops, sizeof nops, g_file[s4.call].data())};
    check(A->patch_group(4, over4, 1, &group4) == KILN_OK && wc_bytes(s4.call) == file4 && s4.run(1) == 102,
          "a patch group over an idle hook on a call that was wrapped: the game's own call is back", why_refused());
    check(A->unpatch(group4) == KILN_OK &&
              wc_wrap(5, s4, 0, "t/wc-b4", &wc_b, &g_wc_b, &hb, &why) == KILN_OK && s4.run(1) == 102 &&
              take_order() == "B",
          "and it can be wrapped again", why);
    A->revoke(hb);
    check(wc_bytes(s4.call) == file4, "the bytes come back");

    // ---- a call someone else changed ----
    const std::vector<uint8_t> file5 = wc_bytes(s5.call);
    std::vector<uint8_t> other = file5;
    const auto rel = static_cast<int32_t>(s1.callee - (s5.call + 5));
    std::memcpy(other.data() + 1, &rel, 4);
    check(A->patch(5, s5.call, other.data(), other.size(), &patch) == KILN_OK, "a patch on another call");
    check(wc_wrap(4, s5, 0, "t/wc-a5", &wc_a, &g_wc_a, &ha, &why) == KILN_ERR_UNAVAILABLE &&
              why.find("a patch of native:beta") != std::string::npos && wc_bytes(s5.call) == other,
          "a wrap is refused and names who patched the call; nothing written", why);
    A->unpatch(patch);
    DWORD old = 0;
    VirtualProtect(reinterpret_cast<void*>(s5.call), 5, PAGE_EXECUTE_READWRITE, &old);
    std::memcpy(reinterpret_cast<void*>(s5.call), other.data(), 5);  // past Kiln
    check(wc_wrap(4, s5, 0, "t/wc-a5", &wc_a, &g_wc_a, &ha, &why) == KILN_ERR_UNAVAILABLE &&
              why.find("changed the call") != std::string::npos && wc_bytes(s5.call) == other,
          "bytes changed past Kiln refuse it too", why);
    std::memcpy(reinterpret_cast<void*>(s5.call), file5.data(), 5);
    // a jump through a register is longer than the call: all of it is read, so the module it goes to is named
    {
        uint8_t was[13], jump[13] = {0x49, 0xBB, 0, 0, 0, 0, 0, 0, 0, 0, 0x41, 0xFF, 0xE3};  // mov r11, imm64; jmp r11
        const auto to = reinterpret_cast<uintptr_t>(&wc_pass<0>);
        std::memcpy(jump + 2, &to, sizeof to);
        std::memcpy(was, reinterpret_cast<const void*>(s5.call), sizeof was);
        std::memcpy(reinterpret_cast<void*>(s5.call), jump, sizeof jump);
        check(wc_wrap(4, s5, 0, "t/wc-a5", &wc_a, &g_wc_a, &ha, &why) == KILN_ERR_UNAVAILABLE &&
                  why.find("another mod or loader changed the call") != std::string::npos &&
                  why.find(".exe+0x") != std::string::npos,
              "a long jump on the call names the module it goes to", why);
        std::memcpy(reinterpret_cast<void*>(s5.call), was, sizeof was);
    }
    // a patch over the call that leaves the call itself as it was: taking it off would write the game's call back
    std::vector<uint8_t> around(reinterpret_cast<const uint8_t*>(s5.call - 4), reinterpret_cast<const uint8_t*>(s5.call + 5));
    check(A->patch(5, s5.call - 4, around.data(), around.size(), &patch) == KILN_OK && wc_bytes(s5.call) == file5,
          "a patch over the call with the call's own bytes");
    check(wc_wrap(4, s5, 0, "t/wc-a5", &wc_a, &g_wc_a, &ha, &why) == KILN_ERR_UNAVAILABLE &&
              why.find("a patch of native:beta") != std::string::npos && wc_bytes(s5.call) == file5 &&
              chain::call_blocker(s5.call, s5.callee) == why,
          "refuses a wrap too", why);
    A->unpatch(patch);

    // ---- another module's change over a wrapped call: the game's call comes back once that change is gone ----
    check(wc_wrap(4, s5, 0, "t/wc-a5", &wc_a, &g_wc_a, &ha, &why) == KILN_OK && s5.run(1) == 102, "free again", why);
    const std::vector<uint8_t> changed5 = wc_bytes(s5.call);
    std::memcpy(reinterpret_cast<void*>(s5.call), other.data(), 5);  // past Kiln, over the wrapped call
    chain::check_foreign();
    {
        const std::vector<chain::CallRow> rows = chain::wrapped_calls();
        check(rows.size() == 1 && rows[0].has_over && rows[0].links.size() == 1, "the list says that the call was changed");
    }
    A->revoke(ha);
    chain::sweep();
    check(wc_bytes(s5.call) == other, "the last wrapper leaves: someone else's bytes are not touched");
    std::memcpy(reinterpret_cast<void*>(s5.call), changed5.data(), 5);  // that mod puts back what it found: Kiln's change
    take_order();
    check(s5.run(1) == 102 && take_order().empty(), "Kiln's change without a wrapper goes straight to the callee");
    chain::sweep();
    check(wc_bytes(s5.call) == file5 && chain::wrapped_calls().empty() && !wc_map_has_calls(),
          "and the next look gives the game its call back");
    check(wc_wrap(4, s5, 0, "t/wc-a5", &wc_a, &g_wc_a, &ha, &why) == KILN_OK, "wrapped again", why);
    std::memcpy(reinterpret_cast<void*>(s5.call), file5.data(), 5);  // past Kiln: the file's bytes
    A->revoke(ha);
    check(wc_bytes(s5.call) == file5 && chain::wrapped_calls().empty() &&
              A->patch(5, s5.call, other.data(), other.size(), &patch) == KILN_OK && A->unpatch(patch) == KILN_OK,
          "someone else put the game's call back first: nothing of Kiln's is left there", why_refused());

    // ---- a call that goes through a jump the linker left ----
    {
        const WcSite s6{at(game_asm_wc6_call), at(&game_asm_wc6_callee), &game_asm_wc6};
        const auto* from = reinterpret_cast<const uint8_t*>(s6.call);
        g_file[s6.call] = std::vector<uint8_t>(from, from + 32);
        g_file[at(game_asm_wc6_jump)] = std::vector<uint8_t>(game_asm_wc6_jump, game_asm_wc6_jump + 8);
        snapshot_file(reinterpret_cast<const void*>(s6.callee));
        const std::vector<uint8_t> file6 = wc_bytes(s6.call);
        const std::vector<uint8_t> jump = wc_bytes(at(game_asm_wc6_jump));
        KilnHandle h6 = 0;
        why.clear();
        check(chain::call_blocker(s6.call, s6.callee).empty() &&
                  wc_wrap(4, s6, 0, "t/wc-jump", &wc_pass<0>, &g_wc_p[0], &h6, &why) == KILN_OK && s6.run(1) == 102 &&
                  wc_bytes(s6.call) != file6 && wc_bytes(at(game_asm_wc6_jump)) == jump,
              "a call through the linker's jump is wrapped by its callee's name; the jump is not touched", why);
        check(A->revoke(h6) == KILN_OK && wc_bytes(s6.call) == file6 && s6.run(1) == 102, "and given back");
        check(!chain::call_blocker(s6.call, s5.callee).empty(), "a jump to another function is no call to this one");
    }

    // ---- the first wrapper finds the registers as the function around the call left them ----
    {
        const WcSite s7{at(game_asm_wc7_call), at(&game_asm_wc7_callee), &game_asm_wc7};
        const auto* from = reinterpret_cast<const uint8_t*>(s7.call);
        g_file[s7.call] = std::vector<uint8_t>(from, from + 32);
        snapshot_file(reinterpret_cast<const void*>(s7.callee));
        KilnHandle h7 = 0;
        why.clear();
        g_wc_seen_reg = 0;
        check(wc_wrap(4, s7, 0, "t/wc-reg", &game_asm_wc7_wrap, &g_wc_reg_next, &h7, &why) == KILN_OK &&
                  s7.run(1) == 102 && g_wc_seen_reg == 0x5eed,
              "the jump from the call to the first wrapper changes no register", why);
        check(A->revoke(h7) == KILN_OK && s7.run(1) == 102, "and given back");
    }

    // ---- installs and removals in any order while two threads call ----
    std::atomic<bool> stop{false};
    std::atomic<int> bad{0};
    const auto calls = [&] {
        while (!stop.load())
            if (s1.run(1) != 102) ++bad;
    };
    std::thread t1(calls), t2(calls);
    static const int orders[6][3] = {{0, 1, 2}, {0, 2, 1}, {1, 0, 2}, {1, 2, 0}, {2, 0, 1}, {2, 1, 0}};
    int failed = 0;
    for (int i = 0; i < 60; ++i) {
        KilnHandle hs[3] = {};
        failed += wc_wrap(4, s1, i % 3, "t/wc-p0", &wc_pass<0>, &g_wc_p[0], &hs[0]) != KILN_OK;
        failed += wc_wrap(5, s1, (i + 1) % 3, "t/wc-p1", &wc_pass<1>, &g_wc_p[1], &hs[1]) != KILN_OK;
        failed += wc_wrap(6, s1, (i + 2) % 3, "t/wc-p2", &wc_pass<2>, &g_wc_p[2], &hs[2]) != KILN_OK;
        for (const int k : orders[i % 6]) failed += A->revoke(hs[k]) != KILN_OK;
    }
    stop = true;
    t1.join();
    t2.join();
    check(bad.load() == 0 && failed == 0, "every call ended in the game's function with its result",
          std::to_string(bad.load()) + " wrong, " + std::to_string(failed) + " refused");
}

int main(int argc, char** argv) {
    // The game's section: the range the hooks service treats as the image.
    auto* base = reinterpret_cast<uint8_t*>(GetModuleHandleW(nullptr));
    auto* dos = reinterpret_cast<IMAGE_DOS_HEADER*>(base);
    auto* nt = reinterpret_cast<IMAGE_NT_HEADERS*>(base + dos->e_lfanew);
    auto* sec = IMAGE_FIRST_SECTION(nt);
    for (unsigned i = 0; i < nt->FileHeader.NumberOfSections; ++i)
        if (!std::memcmp(sec[i].Name, ".game", 5)) {
            kiln::g_image.base = reinterpret_cast<uintptr_t>(base) + sec[i].VirtualAddress;
            kiln::g_image.size = (sec[i].Misc.VirtualSize + 0xFFF) & ~size_t{0xFFF};
            kiln::g_image.text = base + sec[i].VirtualAddress;
            kiln::g_image.text_size = sec[i].Misc.VirtualSize;
        }
    if (!kiln::g_image.base) {
        std::puts("FAIL no .game section");
        return 1;
    }
    wchar_t tmp[MAX_PATH];
    GetTempPathW(MAX_PATH, tmp);
    // per process: the stress run starts several copies at once, and each reads back the hooks.json it wrote
    g_state_dir = std::filesystem::path(tmp) / (L"kiln-hooks-v2-test-" + std::to_wstring(GetCurrentProcessId()));
    if (argc > 1 && !std::strcmp(argv[1], "chaos")) {  // the churn alone, many times (hunting rare chain states)
        g_service->init();
        A = static_cast<const KilnHooksApi*>(g_service->table);
        for (int i = 0; i < 20; ++i) test_chaos();
        std::printf("%d passed, %d failed\n", g_pass, g_fail);
        return g_fail ? 1 : 0;
    }
    if (argc > 1 && !std::strcmp(argv[1], "slots")) {
        g_service->init();
        A = static_cast<const KilnHooksApi*>(g_service->table);
        test_slots();
        std::printf("%d passed, %d failed\n", g_pass, g_fail);
        std::puts(g_fail ? "FAILED" : "all passed");
        return g_fail ? 1 : 0;
    }
    if (argc > 1 && !std::strcmp(argv[1], "targets")) {
        g_service->init();
        A = static_cast<const KilnHooksApi*>(g_service->table);
        test_target_cap();
        std::printf("%d passed, %d failed\n", g_pass, g_fail);
        std::puts(g_fail ? "FAILED" : "all passed");
        return g_fail ? 1 : 0;
    }
    if (argc > 1 && !std::strcmp(argv[1], "far")) {  // a process of its own: it takes all memory near the exe
        g_service->init();
        A = static_cast<const KilnHooksApi*>(g_service->table);
        test_no_memory_near();
        std::printf("%d passed, %d failed\n", g_pass, g_fail);
        std::puts(g_fail ? "FAILED" : "all passed");
        return g_fail ? 1 : 0;
    }
    if (argc > 1 && !std::strcmp(argv[1], "starts")) {  // test_installs_while_threads_start alone (hunting the Wine hang)
        g_service->init();
        A = static_cast<const KilnHooksApi*>(g_service->table);
        test_installs_while_threads_start();
        std::printf("%d passed, %d failed\n", g_pass, g_fail);
        std::puts(g_fail ? "FAILED" : "all passed");
        return g_fail ? 1 : 0;
    }
    if (argc > 1 && !std::strcmp(argv[1], "module")) {  // the foreign-module test alone (a quick run on real Windows)
        g_service->init();
        A = static_cast<const KilnHooksApi*>(g_service->table);
        test_foreign_module();
        std::printf("%d passed, %d failed\n", g_pass, g_fail);
        std::puts(g_fail ? "FAILED" : "all passed");
        return g_fail ? 1 : 0;
    }
    if (argc > 1 && !std::strcmp(argv[1], "groups")) {  // the patch groups alone (many quick runs)
        g_service->init();
        A = static_cast<const KilnHooksApi*>(g_service->table);
        test_patch_groups();
        test_group_switch_as_a_thread_goes_on();
        std::printf("%d passed, %d failed\n", g_pass, g_fail);
        std::puts(g_fail ? "FAILED" : "all passed");
        return g_fail ? 1 : 0;
    }
    if (argc > 1 && !std::strcmp(argv[1], "protect")) {  // kiln.internal.hooks alone (quick repeats on real Windows)
        g_service->init();
        A = static_cast<const KilnHooksApi*>(g_service->table);
        test_protected_ranges();
        std::printf("%d passed, %d failed\n", g_pass, g_fail);
        std::puts(g_fail ? "FAILED" : "all passed");
        return g_fail ? 1 : 0;
    }
    if (argc > 1 && !std::strcmp(argv[1], "tls64"))  // push the caller-table slot into TlsExpansionSlots
        for (int i = 0; i < 70; ++i) TlsAlloc();
    std::printf("hooks_v2_test: game section %p +0x%zx, tls %s\n", reinterpret_cast<void*>(kiln::g_image.base),
                kiln::g_image.size, argc > 1 ? argv[1] : "normal");

    if (!g_service || !g_service->init || !g_service->init()) {
        std::puts("FAIL kiln.hooks service did not initialise");
        return 1;
    }
    // dev.21 (WP-F4): early plugins get the service before svc::init_all; safe idle takes it away again
    g_service->available = false;
    check(kiln::hooks::serve_early() && g_service->available, "serve_early() makes kiln.hooks available to early plugins");
    kiln::hooks::withdraw_early();
    check(!g_service->available, "withdraw_early() takes it away again (safe idle)");
    g_service->available = true;
    check(kiln::hooks::ensure_ready() && chain::ready(), "ensure_ready() is idempotent (core code that hooks before the services start)");
    A = static_cast<const KilnHooksApi*>(g_service->table);
    check(A->header.version == KILN_HOOKS_VERSION && A->header.size == sizeof(KilnHooksApi), "service table is v2",
          "size " + std::to_string(A->header.size));
    check(A->raw_detour && A->caller && A->detour2 && A->call_original2 && A->mid2 && A->map_json, "every v2 entry is set");

    test_code_inspection();
    test_write_across_pages();
    test_write_limits_and_guards();
    test_code_range_limit();
    test_code_lock_order();
    test_code_wait_during_stop();
    test_raw_chain_9args();
    test_floats();
    test_structured();
    test_ordering();
    test_newest_first();
    test_link_aliases();
    test_mid();
    test_two_mid_links_one_place();
    test_mid_registers_and_flags();
    test_v1_compat();
    test_continuation_after_revoke();
    test_faults_and_exceptions();
    test_foreign();
    test_callsite_neighbour();
    test_game_destination_map();
    test_analyze();
    test_map_file_and_extension();
    test_threads();
    test_chaos();
    test_reinstall_shares_original();
    test_first_install_under_load();
    test_parked_threads();
    test_many_threads_stopped();
    test_installs_while_threads_start();
    test_client_header();
    test_thread_tables();
    test_mid_entry_semantics();
    for (int mode = 0; mode < 4; ++mode) test_reinstall_live(mode);
    test_revival();
    test_map_robust();
    test_refused_target();
    test_symbol_cache_and_counts();
    test_foreign_module();
    test_revoked_owner();
    test_entry_check();
    test_site_check();
    test_protected_ranges();
    test_brought_prologue();
    test_patch_groups();
    test_group_switch_as_a_thread_goes_on();
    test_wrapped_calls();

    {
        std::lock_guard lock(g_log_mutex);
        size_t errors = 0;
        for (const auto& l : g_lines)
            if (l[0] == 'E' && l.find("faulted") == std::string::npos && l.find("t/bad-bytes") == std::string::npos && l.find("could not detour rva") == std::string::npos) ++errors, std::printf("  unexpected log: %s\n", l.c_str());
        if (errors) ++g_fail;
    }
    std::printf("%d passed, %d failed\n", g_pass, g_fail);
    std::puts(g_fail ? "FAILED" : "all passed");
    std::error_code ec;
    std::filesystem::remove_all(g_state_dir, ec);
    return g_fail ? 1 : 0;
}
