// SPDX-License-Identifier: MIT
// The Native tier through the Gate (dev.32 round 3, G5a) under Wine, no game: the real kiln.hooks (hooks*.cpp), its
// Native tier (hooks_gate.cpp), and the real Gate (gate_core.cpp + gate_service.cpp), with the rest of kiln-core
// stubbed. The "game" is this exe (its .text, .rdata and .data); gate-native-mod.dll plays an old native mod calling
// kiln.hooks' old members, kiln-gate-own.dll a kiln/services DLL of this build (Kiln's own binder code: api.cpp's loader
// tells the Native tier), kiln-gate-plugin.dll a plugin with a kiln-*.dll name (a caller like any other).
//  - classification of real memory: the exe's code, read-only data and data, private and executable pages, reserved,
//    no-access and guard pages, another module's and Kiln's own image, a range over two classes;
//  - the old write lands when it is made (any thread) and is recorded at the next turn as the calling module's raw entry
//    ("hooks:gate-native-mod.dll"), kept when that module goes; Kiln's own module is not recorded; unmapped memory still
//    answers KILN_ERR_NOT_FOUND;
//  - write_owned: a generation-0 owner's lands now, recorded and reverted at its removal (compare-before-write); a
//    generation-1 owner's is the Gate's RAW_WRITE (queued off the world thread, at once on it, refused for game code);
//  - the old read is a guarded copy as before, counted per module; read_owned is a Gate raw view (classified, budgeted,
//    REVOKED for a gone owner); pages that turn guarded, no-access or decommitted after a read saw them are refused on the
//    next read, PAGE_GUARD kept and the destination untouched, across a page boundary too (Codex R2-01); a readable source
//    and a destination that cannot be written: the normal read refusal (read_owned KILN_ERR_NOT_FOUND, kiln.gate raw_read
//    KILN_ERR_UNAVAILABLE), no fault out of either table (Codex R3-01);
//  - fix-read-perf (0.2.0-dev.32.1): reads after a working-set trim, a trimmed page turned guard, a page made executable,
//    freed memory and its addresses taken by guard pages, a region split by a protection change, reads across region
//    boundaries and another thread's stack guard page (never touched); read_owned costs the same anywhere in a 344 MB
//    uniform region (budget: 20 µs on Windows, where dev.32 took 0.5 ms at its start; 100 µs under Wine), also while the
//    thread reads 24 other allocations in turn (10 µs), and KilnApi.world from JIT code is priced;
//  - module-unload (0.2.0-dev.32.2): gate-unload-mod.dll loaded, read and freed: the loader tells the unload while the image
//    is still mapped (a classification then does not keep it), its old range is asked of the system afterwards (unmapped:
//    refused without a fault; guard pages there: PAGE_GUARD kept; private memory there: game data), and KilnApi.world from
//    code there now is not the gone DLL's;
//  - patch is the owner's raw patch, closed by unpatch ("unpatched") and revoke_owner ("restored"); a RAW_PATCH through
//    kiln.gate is restored when its owner retires;
//  - "sym:" refs through sigdb; KilnApi's advanced members counted per module in hooks.json "nativeTier";
//  - without the Gate, every member as before;
//  - note_owned (G5b): a hosted loader's own write (bytes already there) becomes its sub-owner's raw entry
//    ("emf:<pkg>" from kiln.gate bind_foreign), notes of one place coalesce, revoking the host reverts what still holds the
//    noted bytes (compare-before-write) and keeps a KEEP note; refused arguments; UNAVAILABLE without the Gate.
//   native/core/tests/test-hooks-gate.sh
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <map>
#include <mutex>
#include <set>
#include <string>
#include <thread>
#include <vector>

#include "game_functions/common.g.h"

#include "common.h"
#include "guard.h"
#include "image.h"
#include "log.h"
#include "registry.h"
#include "services/game_functions_core.h"
#include "services/gate_host.h"
#include "services/hooks_chain.h"
#include "services/hooks_internal.h"
#include "services/kiln_gate.h"
#include "services/kiln_hooks.h"
#include "services/service.h"
#include "sigdb.h"
#include "tick.h"
#include "worldinfo.h"

// ---------------------------------------------------------------------------------------------------------------------
// Stubs for the rest of kiln-core
namespace {
std::mutex g_log_mutex;
std::vector<std::string> g_lines;
std::mutex& g_map_mutex = *new std::mutex;
std::vector<std::string>& g_map_writes = *new std::vector<std::string>;
std::filesystem::path g_state_dir;
std::vector<kiln::svc::Service*> g_services;
std::mutex g_owner_mutex;
std::map<KilnOwner, std::string> g_owner_names = {{0, "kiln"}};
std::set<KilnOwner> g_retired;
KilnOwner g_next_owner = 100;
struct Observer {
    KilnOwner observer;
    void(KILN_CALL* fn)(KilnOwner, void*);
    void* user;
};
std::vector<Observer> g_observers;
DWORD g_world_thread = 0;  // the server world's thread (the test's main thread)
uintptr_t g_counter = 0;   // the sigdb symbol "test/counter" (a VirtualAlloc'd page)
}  // namespace

namespace kiln {
ImageInfo g_image;
const ImageInfo& image() { return g_image; }
const Paths& paths() {
    static Paths p;
    p.state = g_state_dir;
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
    if (file.filename() == L"hooks.json") {
        std::lock_guard lock(g_map_mutex);
        g_map_writes.emplace_back(text);
    }
    return true;
}
bool read_file(const std::filesystem::path&, std::string*) { return false; }
std::string jsonc_to_json(std::string_view text) { return std::string(text); }
namespace log {
void writef(int level, const char*, const char* fmt, ...) {
    char buf[2048];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    std::lock_guard lock(g_log_mutex);
    g_lines.push_back(std::string(level == KILN_LOG_ERROR ? "E " : level == KILN_LOG_WARN ? "W " : "I ") + buf);
}
}  // namespace log
namespace guard {
bool task(KilnTaskFn fn, void* user, unsigned long* code) {
    __try {
        fn(user);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        if (code) *code = GetExceptionCode();
        return false;
    }
}
}  // namespace guard
namespace reg {
KilnOwner owner_create(std::string_view id) {
    std::lock_guard l(g_owner_mutex);
    const KilnOwner o = ++g_next_owner;
    g_owner_names[o] = std::string(id);
    return o;
}
std::string owner_name(KilnOwner o) {
    std::lock_guard l(g_owner_mutex);
    auto it = g_owner_names.find(o);
    return it == g_owner_names.end() || g_retired.count(o) ? "(revoked)" : it->second;
}
bool owner_alive(KilnOwner o) {
    std::lock_guard l(g_owner_mutex);
    return o && g_owner_names.count(o) && !g_retired.count(o);
}
KilnOwner owner_find(std::string_view id) {  // registry.cpp's: the newest live owner with exactly this id
    std::lock_guard l(g_owner_mutex);
    KilnOwner best = 0;
    for (const auto& [o, name] : g_owner_names)
        if (o > best && name == id && !g_retired.count(o)) best = o;
    return best;
}
void owner_revoke(KilnOwner o) {
    std::vector<Observer> obs;
    {
        std::lock_guard l(g_owner_mutex);
        if (!g_owner_names.count(o) || !g_retired.insert(o).second) return;
        obs = g_observers;
    }
    for (const Observer& x : obs)
        if (x.observer != o) x.fn(o, x.user);
}
KilnResult add_owner_retiring(KilnOwner observer, OwnerRetiringFn fn, void* user, KilnHandle*) {
    std::lock_guard l(g_owner_mutex);
    g_observers.push_back(Observer{observer, fn, user});
    return KILN_OK;
}
KilnResult remove_owner_retiring(KilnHandle) { return KILN_ERR_NOT_FOUND; }
}  // namespace reg
namespace tick {
bool typed_install_pre() { return false; }
KilnResult session(KilnSessionInfo* out) { *out = {}; out->size = sizeof *out; return KILN_OK; }
KilnResult subscribe_world(KilnOwner, KilnWorldEventFn, void*, KilnHandle*) { return KILN_ERR_UNAVAILABLE; }
bool on_world_thread(uint32_t kind) { return kind == KILN_WORLD_SERVER && GetCurrentThreadId() == g_world_thread; }
}  // namespace tick
namespace worldinfo {
uintptr_t world(uint32_t kind) { return kind == KILN_WORLD_SERVER ? 0x1000 : 0; }
uintptr_t singleton(uintptr_t, std::string_view name) { return name == "ServerPlayers" ? 0x2000 : 0; }
}  // namespace worldinfo
namespace sigdb {
bool symbol(std::string_view name, uintptr_t* out) {
    if (name != "test/counter" || !g_counter) return false;
    *out = g_counter;
    return true;
}
bool constant(std::string_view name, int64_t* out) {
    if (name != "test/size") return false;
    *out = 42;
    return true;
}
bool any_symbol(std::string_view name, uintptr_t* out) { return symbol(name, out); }
bool any_constant(std::string_view name, int64_t* out) { return constant(name, out); }
std::vector<uintptr_t> scan_code(const Pattern&, size_t) { return {}; }
bool hole_value_at(const Pattern&, uintptr_t, std::string_view, int64_t*) { return false; }
bool load_fragment(std::string_view, const std::filesystem::path&, const std::filesystem::path&, FragmentSummary*,
                   std::string*, KilnOwner) {
    return false;
}
bool unload_fragment(std::string_view) { return false; }
bool file_bytes(uintptr_t a, uint8_t* out, size_t n) {
    std::memcpy(out, reinterpret_cast<const void*>(a), n);
    return true;
}
std::string code_difference_note(uintptr_t, const uint8_t*, const uint8_t*, size_t, size_t) { return {}; }
std::string symbol_name_at(uintptr_t) { return {}; }
std::vector<LiveDiff> live_differs() { return {}; }
uint64_t sig_revision() { return 1; }
bool sig(std::string_view, SigInfo*) { return false; }
bool sig_status(std::string_view, uintptr_t*, SigStatus*, std::string*) { return false; }
bool sig_at(uintptr_t, SigInfo*) { return false; }
bool fingerprint(uintptr_t, hooks::fp::Fingerprint*) { return false; }
}  // namespace sigdb
namespace caps {
void fragment_rows(std::string_view) {}
void fragment_gone(std::string_view) {}
}  // namespace caps
namespace svc {
Registrar::Registrar(Service* s) { g_services.push_back(s); }
}  // namespace svc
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
bool has(const std::string& hay, const std::string& needle) { return hay.find(needle) != std::string::npos; }

kiln::svc::Service* service(const char* name) {
    for (auto* s : g_services)
        if (std::strcmp(s->name, name) == 0) return s;
    return nullptr;
}

using WriteFn = KilnResult (*)(const KilnHooksApi*, uintptr_t, const void*, size_t);
using ReadFn = KilnResult (*)(const KilnHooksApi*, uintptr_t, void*, size_t);
using PatchFn = KilnResult (*)(const KilnHooksApi*, KilnOwner, uintptr_t, const void*, size_t, KilnHandle*);
using CodeFn = const void* (*)();
struct Mod {
    HMODULE h = nullptr;
    WriteFn write = nullptr;
    ReadFn read = nullptr;
    PatchFn patch = nullptr;
    CodeFn code = nullptr;
};
Mod load_mod(const wchar_t* file) {
    wchar_t exe[MAX_PATH];
    const DWORD n = GetModuleFileNameW(nullptr, exe, MAX_PATH);
    const auto path = std::filesystem::path(std::wstring(exe, n)).parent_path() / file;
    Mod m;
    m.h = LoadLibraryW(path.c_str());
    if (!m.h) return m;
    m.write = reinterpret_cast<WriteFn>(GetProcAddress(m.h, "mod_write"));
    m.read = reinterpret_cast<ReadFn>(GetProcAddress(m.h, "mod_read"));
    m.patch = reinterpret_cast<PatchFn>(GetProcAddress(m.h, "mod_patch"));
    m.code = reinterpret_cast<CodeFn>(GetProcAddress(m.h, "mod_code"));
    return m;
}

const KilnHooksApi* H = nullptr;
uint64_t g_step = 0;
void turn() { kiln::gate::turn(KILN_WORLD_SERVER, ++g_step); }
std::string report() {
    const KilnGateApi* g = kiln::gate::table();
    size_t len = 0;
    g->report_json(nullptr, 0, &len);
    std::string s(len + 1, '\0');
    g->report_json(s.data(), s.size(), &len);
    s.resize(len);
    return s;
}
std::string addr(uintptr_t a, size_t n) {
    char b[64];
    std::snprintf(b, sizeof b, "addr:0x%llx:%zu", static_cast<unsigned long long>(a), n);
    return b;
}
uint32_t u32(uintptr_t a) {
    uint32_t v;
    std::memcpy(&v, reinterpret_cast<const void*>(a), 4);
    return v;
}

// the game: this exe's sections
int g_data_var = 7;                                // .data
const char g_rodata[] = "kiln-gate-test read-only";  // .rdata
__declspec(noinline) int game_code(int x) { return x * 3 + g_data_var; }

void setup_image() {
    const auto base = reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr));
    const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
    const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(base + dos->e_lfanew);
    kiln::g_image.base = base;
    kiln::g_image.size = nt->OptionalHeader.SizeOfImage;
    const IMAGE_SECTION_HEADER* sh = IMAGE_FIRST_SECTION(nt);
    for (unsigned i = 0; i < nt->FileHeader.NumberOfSections; ++i)
        if ((sh[i].Characteristics & IMAGE_SCN_MEM_EXECUTE) && !kiln::g_image.text) {
            kiln::g_image.text = reinterpret_cast<const uint8_t*>(base + sh[i].VirtualAddress);
            kiln::g_image.text_size = sh[i].Misc.VirtualSize;
        }
    kiln::g_image.side = KILN_SIDE_SERVER;
}

void test_without_gate(const Mod& mod) {
    // kiln.gate is not running yet (an early plugin, safe idle): every member as before the Gate, nothing recorded
    auto* page = static_cast<uint8_t*>(VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
    const uint32_t v = 0x1234;
    check(mod.write(H, reinterpret_cast<uintptr_t>(page), &v, 4) == KILN_OK && u32(reinterpret_cast<uintptr_t>(page)) == 0x1234,
          "no Gate: the old write lands as before");
    uint32_t r = 0;
    check(mod.read(H, reinterpret_cast<uintptr_t>(page), &r, 4) == KILN_OK && r == 0x1234, "no Gate: the old read reads as before");
    check(mod.read(H, 0x10, &r, 4) == KILN_ERR_NOT_FOUND, "no Gate: an unreadable address is KILN_ERR_NOT_FOUND as before");
    const KilnOwner o = kiln::reg::owner_create("mod:early");
    check(H->write_owned(o, reinterpret_cast<uintptr_t>(page) + 4, &v, 4) == KILN_OK && u32(reinterpret_cast<uintptr_t>(page) + 4) == 0x1234,
          "no Gate: write_owned writes now");
    check(H->read_owned(o, reinterpret_cast<uintptr_t>(page), &r, 4) == KILN_OK && r == 0x1234, "no Gate: read_owned reads");
    const uint32_t before = 0;
    check(H->note_owned(o, reinterpret_cast<uintptr_t>(page) + 4, &before, &v, 4, KILN_GATE_REMOVAL_REVERT, KilnStr{nullptr, 0}) ==
              KILN_ERR_UNAVAILABLE,
          "no Gate: note_owned records nothing (KILN_ERR_UNAVAILABLE)");
    VirtualFree(page, 0, MEM_RELEASE);
}

// note_owned (G5b): a hosted loader's own write, as kiln-set, kiln-shroudtopia and kiln-emf's get_component diff make them
void test_noted() {
    auto* page = static_cast<uint8_t*>(VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
    const auto p = reinterpret_cast<uintptr_t>(page);
    const KilnGateApi* G = kiln::gate::table();
    const KilnOwner host = kiln::reg::owner_create("plugin:kiln-emf");
    KilnOwner sub = 0, same = 0, other = 0;
    const KilnStr emf{"emf", 3}, pkg{"Big_Stacks", 10}, pkg2{"herald", 6};
    check(G->bind_foreign(host, emf, pkg, &sub) == KILN_OK && sub && G->bind_foreign(host, emf, KilnStr{"big_stacks", 10}, &same) == KILN_OK &&
              same == sub && G->bind_foreign(host, emf, pkg2, &other) == KILN_OK && other && other != sub,
          "bind_foreign: one sub-owner per package (names fold to lower case), another for another package");
    // the host's own write, then the note: the bytes are not written again
    const uint32_t zero = 0, a = 0x41, b = 0x42, c = 0x43;
    std::memcpy(page, &a, 4);
    const std::string src = "emf get_component CurrentTransform e:7";
    check(H->note_owned(sub, p, &zero, &a, 4, KILN_GATE_REMOVAL_REVERT, KilnStr{src.data(), src.size()}) == KILN_OK && u32(p) == 0x41,
          "note_owned records the host's write without writing");
    std::memcpy(page, &b, 4);
    check(H->note_owned(sub, p, &a, &b, 4, KILN_GATE_REMOVAL_REVERT, KilnStr{src.data(), src.size()}) == KILN_OK, "a second note of the place");
    std::memcpy(page + 8, &a, 4);
    H->note_owned(sub, p + 8, &zero, &a, 4, KILN_GATE_REMOVAL_REVERT, KilnStr{nullptr, 0});
    std::memcpy(page + 16, &a, 4);
    H->note_owned(sub, p + 16, &zero, &a, 4, KILN_GATE_REMOVAL_KEEP, KilnStr{nullptr, 0});
    std::memcpy(page + 24, &c, 4);
    H->note_owned(other, p + 24, &zero, &c, 4, KILN_GATE_REMOVAL_REVERT, KilnStr{nullptr, 0});
    turn();
    const std::string r = report();
    check(has(r, "{\"ref\":\"" + addr(p, 4) + "\",\"kind\":\"write\",\"who\":\"emf:big_stacks\",\"generation\":0"),
          "...as the package's raw entry, generation 0, named emf:<pkg>", r.substr(0, 600));
    check(has(r, "\"source\":\"" + src + "\"") && has(r, "\"writes\":2"), "...with the host's label; two notes of one place: one row, 2 writes");
    check(has(r, "\"who\":\"emf:herald\""), "another package's note is its own row");
    // the game changes one of them; then the host goes: its packages go with it
    std::memcpy(page + 8, &c, 4);
    kiln::reg::owner_revoke(host);
    turn();
    turn();
    check(u32(p) == 0 && u32(p + 24) == 0, "revoking the host reverts its packages' noted bytes still in place (the first before)");
    check(u32(p + 8) == 0x43, "...keeps a place the game changed since (drifted)");
    check(u32(p + 16) == 0x41, "...and keeps a KEEP note's bytes (the host puts them back itself)");
    // refusals
    check(H->note_owned(0, p, &zero, &a, 4, 0, KilnStr{nullptr, 0}) == KILN_ERR_INVALID_ARGUMENT &&
              H->note_owned(other, p, nullptr, &a, 4, 0, KilnStr{nullptr, 0}) == KILN_ERR_INVALID_ARGUMENT &&
              H->note_owned(other, p, &zero, &a, 0, 0, KilnStr{nullptr, 0}) == KILN_ERR_INVALID_ARGUMENT &&
              H->note_owned(other, p, &zero, &a, 4097, 0, KilnStr{nullptr, 0}) == KILN_ERR_INVALID_ARGUMENT &&
              H->note_owned(other, p, &zero, &a, 4, 7, KilnStr{nullptr, 0}) == KILN_ERR_INVALID_ARGUMENT,
          "note_owned refuses owner 0, NULL bytes, 0 or over 4096 bytes and a bad removal");
    check(H->note_owned(other, p, &zero, &a, 4, 0, KilnStr{nullptr, 0}) == KILN_ERR_REVOKED, "a revoked package: KILN_ERR_REVOKED");
    const KilnOwner live = kiln::reg::owner_create("mod:old2");
    check(H->note_owned(live, p, reinterpret_cast<const void*>(0x10), &a, 4, 0, KilnStr{nullptr, 0}) == KILN_ERR_NOT_FOUND,
          "unreadable before bytes: KILN_ERR_NOT_FOUND");
    VirtualFree(page, 0, MEM_RELEASE);
}

void test_classification(const Mod& mod, const Mod& own) {
    using kiln::hooks::raw_classify;
    check(raw_classify(reinterpret_cast<uintptr_t>(&game_code), 4) == KILN_GATE_RAW_GAME_CODE, "the exe's code: game code");
    check(raw_classify(reinterpret_cast<uintptr_t>(&g_data_var), 4) == KILN_GATE_RAW_GAME_DATA, "the exe's .data: game data");
    check(raw_classify(reinterpret_cast<uintptr_t>(g_rodata), 4) == KILN_GATE_RAW_GAME_RDATA, "the exe's .rdata: game read-only data");
    check(raw_classify(kiln::g_image.base, 2) == KILN_GATE_RAW_GAME_RDATA, "the exe's headers: read-only");
    auto* rw = static_cast<uint8_t*>(VirtualAlloc(nullptr, 8192, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
    auto* rx = static_cast<uint8_t*>(VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE));
    auto* res = static_cast<uint8_t*>(VirtualAlloc(nullptr, 4096, MEM_RESERVE, PAGE_NOACCESS));
    auto* na = static_cast<uint8_t*>(VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_NOACCESS));
    auto* guard = static_cast<uint8_t*>(VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE | PAGE_GUARD));
    check(raw_classify(reinterpret_cast<uintptr_t>(rw) + 100, 8) == KILN_GATE_RAW_GAME_DATA, "private read/write memory: game data");
    check(raw_classify(reinterpret_cast<uintptr_t>(rx), 8) == KILN_GATE_RAW_OTHER_IMAGE,
          "executable memory outside any module: another module's (JIT, trampolines), not game data");
    check(raw_classify(reinterpret_cast<uintptr_t>(res), 4) == KILN_GATE_RAW_UNMAPPED, "reserved memory: unmapped");
    check(raw_classify(reinterpret_cast<uintptr_t>(na), 4) == KILN_GATE_RAW_UNMAPPED, "no-access pages: unmapped");
    check(raw_classify(reinterpret_cast<uintptr_t>(guard), 4) == KILN_GATE_RAW_UNMAPPED, "guard pages: unmapped");
    check(raw_classify(0, 4) == KILN_GATE_RAW_UNMAPPED && raw_classify(0x10, 4) == KILN_GATE_RAW_UNMAPPED, "null and low memory: unmapped");
    check(raw_classify(reinterpret_cast<uintptr_t>(GetModuleHandleW(L"kernel32.dll")) + 0x1000, 4) == KILN_GATE_RAW_OTHER_IMAGE,
          "another module's image");
    check(raw_classify(reinterpret_cast<uintptr_t>(mod.code()), 4) == KILN_GATE_RAW_OTHER_IMAGE, "a native mod's DLL: another module's image");
    check(raw_classify(reinterpret_cast<uintptr_t>(own.code()), 4) == KILN_GATE_RAW_KILN_IMAGE, "a kiln-*.dll: Kiln's own image");
    // a range over two regions takes the more restrictive class (data, then no-access)
    auto* two = static_cast<uint8_t*>(VirtualAlloc(nullptr, 8192, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
    DWORD old = 0;
    VirtualProtect(two + 4096, 4096, PAGE_NOACCESS, &old);
    check(raw_classify(reinterpret_cast<uintptr_t>(two) + 4090, 12) == KILN_GATE_RAW_UNMAPPED, "data running into a no-access page: unmapped");
    check(raw_classify(reinterpret_cast<uintptr_t>(two) + 4000, 90) == KILN_GATE_RAW_GAME_DATA, "...and data alone: game data");
    VirtualFree(rx, 0, MEM_RELEASE);
    VirtualFree(res, 0, MEM_RELEASE);
    VirtualFree(na, 0, MEM_RELEASE);
    VirtualFree(guard, 0, MEM_RELEASE);
    VirtualFree(two, 0, MEM_RELEASE);
    VirtualFree(rw, 0, MEM_RELEASE);
    // symbol refs
    uintptr_t a = 0;
    size_t n = 0;
    check(kiln::hooks::raw_symbol_ref("sym:test/counter+0x10:4", &a, &n) && a == g_counter + 0x10 && n == 4, "sym:<name>+0x10:4");
    check(kiln::hooks::raw_symbol_ref("sym:test/counter:8", &a, &n) && a == g_counter && n == 8, "sym:<name>:8 (no offset)");
    check(kiln::hooks::raw_symbol_ref("sym:test/counter-0x8:2", &a, &n) && a == g_counter - 8, "sym:<name>-0x8:2");
    check(!kiln::hooks::raw_symbol_ref("sym:nope+0:4", &a, &n) && !kiln::hooks::raw_symbol_ref("sym:test/counter+0x10", &a, &n) &&
              !kiln::hooks::raw_symbol_ref("sym:test/counter:0", &a, &n) && !kiln::hooks::raw_symbol_ref("game:items/wood/maxStack:4", &a, &n),
          "an unknown symbol, no length, a zero length and a game path resolve to nothing here");
}

void test_old_members(const Mod& mod, const Mod& own, const Mod& plug) {
    auto* page = static_cast<uint8_t*>(VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
    const auto p = reinterpret_cast<uintptr_t>(page);
    // the old write from a job thread: lands before the call returns, recorded at the next turn
    std::atomic<bool> landed{false};
    std::thread job([&] {
        const uint32_t v = 0xabcd;
        landed = mod.write(H, p + 16, &v, 4) == KILN_OK && u32(p + 16) == 0xabcd;
    });
    job.join();
    check(landed, "the old write from another thread lands when it is made (as before the Gate)");
    check(!has(report(), addr(p + 16, 4)), "...nothing recorded before the Gate's turn");
    turn();
    const std::string rep = report();
    check(has(rep, "{\"ref\":\"" + addr(p + 16, 4) + "\",\"kind\":\"write\",\"who\":\"hooks:gate-native-mod.dll\",\"generation\":0,\"class\":\"data\""),
          "at the turn it is a raw entry of the module that wrote it", rep.substr(0, 600));
    check(has(rep, "\"source\":\"kiln.hooks write\""), "its source names the old member");
    // the same through Kiln's own module: binder access, not recorded
    const uint32_t w = 0x5555;
    check(own.write(H, p + 32, &w, 4) == KILN_OK && u32(p + 32) == 0x5555, "Kiln's own module writes as before");
    turn();
    check(!has(report(), addr(p + 32, 4)), "...and is no mod's raw entry");
    // a plugin's DLL named kiln-*.dll is no service of Kiln's: its write is its raw entry
    check(plug.write(H, p + 40, &w, 4) == KILN_OK, "a kiln-*.dll plugin writes");
    turn();
    check(has(report(), "\"ref\":\"" + addr(p + 40, 4) + "\",\"kind\":\"write\",\"who\":\"hooks:kiln-gate-plugin.dll\""),
          "...recorded as its raw entry: a file name makes no module Kiln's own");
    // results as before
    check(mod.write(H, 0x10, &w, 4) == KILN_ERR_NOT_FOUND, "the old write into unmapped memory: KILN_ERR_NOT_FOUND as before");
    uint32_t r = 0;
    check(mod.read(H, p + 16, &r, 4) == KILN_OK && r == 0xabcd, "the old read reads as before (counted per module)");
    check(mod.read(H, 0x10, &r, 4) == KILN_ERR_NOT_FOUND, "the old read of unmapped memory: KILN_ERR_NOT_FOUND as before");
    check(own.read(H, p + 32, &r, 4) == KILN_OK && r == 0x5555, "Kiln's own module reads as before");
    // the module's write is kept when the module goes (no owner to revert for)
    VirtualFree(page, 0, MEM_RELEASE);
}

void test_owned(const Mod&) {
    auto* page = static_cast<uint8_t*>(VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
    const auto p = reinterpret_cast<uintptr_t>(page);
    const KilnOwner old = kiln::reg::owner_create("mod:old"), nw = kiln::reg::owner_create("mod:new");
    const uint32_t a = 0x11, b = 0x22, c = 0x33;
    // generation 0: now, recorded, reverted at removal
    std::atomic<bool> now{false};
    std::thread job([&] { now = H->write_owned(old, p, &a, 4) == KILN_OK && u32(p) == 0x11; });
    job.join();
    check(now, "write_owned of a generation-0 owner lands at once on any thread");
    H->write_owned(old, p + 4, &b, 4);
    turn();
    check(has(report(), "{\"ref\":\"" + addr(p, 4) + "\",\"kind\":\"write\",\"who\":\"old\",\"generation\":0,\"class\":\"data\""),
          "...recorded as the owner's raw entry");
    std::memcpy(page + 4, &c, 4);  // the game changed the second one since
    kiln::reg::owner_revoke(old);
    turn();
    turn();
    check(u32(p) == 0 && u32(p + 4) == 0x33, "its removal reverts what still holds its bytes and keeps what the game changed");
    check(has(report(), "drifted") && has(report(), "reverted"), "...reported reverted and drifted");
    // generation 1: kiln.gate's RAW_WRITE
    std::atomic<KilnResult> rc{KILN_ERR_INTERNAL};
    std::thread job2([&] { rc = H->write_owned(nw, p + 8, &a, 4); });
    job2.join();
    check(rc == KILN_OK && u32(p + 8) == 0, "write_owned of a generation-1 owner off the world thread: queued for the Gate's turn");
    turn();
    check(u32(p + 8) == 0x11, "...applied at the turn");
    check(H->write_owned(nw, p + 12, &b, 4) == KILN_OK && u32(p + 12) == 0x22, "on the world thread: at once (NOW)");
    uint8_t ret = 0xc3;
    check(H->write_owned(nw, reinterpret_cast<uintptr_t>(&game_code), &ret, 1) == KILN_ERR_UNAVAILABLE &&
              *reinterpret_cast<const uint8_t*>(&game_code) != 0xc3,
          "a generation-1 data write into game code is refused (gate:raw_unsafe), nothing written");
    std::vector<uint8_t> big(5000, 1);
    check(H->write_owned(nw, p, big.data(), big.size()) == KILN_ERR_INVALID_ARGUMENT, "generation 1: more than 4096 bytes is refused");
    // read_owned: a raw view
    uint32_t r = 0;
    check(H->read_owned(nw, p + 8, &r, 4) == KILN_OK && r == 0x11, "read_owned reads through the Gate");
    check(H->read_owned(nw, 0x10, &r, 4) == KILN_ERR_NOT_FOUND, "read_owned of unmapped memory: KILN_ERR_NOT_FOUND");
    check(H->read_owned(old, p, &r, 4) == KILN_ERR_REVOKED, "read_owned of a gone owner: KILN_ERR_REVOKED");
    check(H->read_owned(nw, p, &r, (size_t{1} << 20) + 1) == KILN_ERR_INVALID_ARGUMENT, "read_owned over 1 MiB: KILN_ERR_INVALID_ARGUMENT");
    check(H->write_owned(0, p, &a, 4) == KILN_ERR_INVALID_ARGUMENT && H->read_owned(0, p, &r, 4) == KILN_ERR_INVALID_ARGUMENT,
          "owner 0: KILN_ERR_INVALID_ARGUMENT");
    // a symbol ref through kiln.gate's raw tier, resolved by the back-end
    const std::string ref = "raw[sym:test/counter+0x10:4]";
    KilnGateWrite gw{};
    gw.size = sizeof gw;
    gw.kind = KILN_GATE_RAW_WRITE;
    gw.ref = KilnStr{ref.data(), ref.size()};
    gw.value.type = KILN_CV_INT;
    gw.value.i = 0x77;
    uint64_t t = 0;
    kiln::gate::table()->write(nw, &gw, &t);
    turn();
    check(u32(g_counter + 0x10) == 0x77 && has(report(), "\"ref\":\"sym:test/counter+0x10:4\""),
          "kiln.gate raw[sym:...] resolved through sigdb, named by its symbol in the report");
    VirtualFree(page, 0, MEM_RELEASE);
}

// Codex R2-01: read_owned asks about the pages it reads at every read (nothing remembered between reads)
void test_read_changes() {
    auto* two = static_cast<uint8_t*>(VirtualAlloc(nullptr, 8192, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
    const auto p = reinterpret_cast<uintptr_t>(two);
    std::memset(two, 0x5a, 8192);
    const KilnOwner o = kiln::reg::owner_create("mod:reader");
    constexpr uint64_t kAsWas = 0xeeeeeeeeeeeeeeeeull, kData = 0x5a5a5a5a5a5a5a5aull;
    uint64_t v = 0;
    auto read = [&](uintptr_t a) {
        v = kAsWas;
        return H->read_owned(o, a, &v, 8);
    };
    auto guarded = [](uintptr_t a) {
        MEMORY_BASIC_INFORMATION m{};
        return VirtualQuery(reinterpret_cast<const void*>(a), &m, sizeof m) && (m.Protect & PAGE_GUARD);
    };
    DWORD was = 0;
    check(read(p + 8) == KILN_OK && v == kData, "read_owned of fresh data");
    VirtualProtect(two, 4096, PAGE_READWRITE | PAGE_GUARD, &was);
    check(read(p + 8) == KILN_ERR_NOT_FOUND && read(p + 8) == KILN_ERR_NOT_FOUND && v == kAsWas && guarded(p),
          "...a guard page since: refused twice, PAGE_GUARD kept, nothing copied");
    VirtualProtect(two, 4096, PAGE_READWRITE, &was);
    check(read(p + 8) == KILN_OK && v == kData, "...readable again: reads");
    VirtualProtect(two, 4096, PAGE_NOACCESS, &was);
    check(read(p + 8) == KILN_ERR_NOT_FOUND && v == kAsWas, "...no-access since: refused, nothing copied");
    VirtualProtect(two, 4096, PAGE_READWRITE, &was);
    check(read(p + 4092) == KILN_OK && v == kData, "a read across two pages");
    VirtualFree(two + 4096, 4096, MEM_DECOMMIT);
    check(read(p + 4092) == KILN_ERR_NOT_FOUND && v == kAsWas, "...its second page decommitted since: refused, nothing copied");
    VirtualAlloc(two + 4096, 4096, MEM_COMMIT, PAGE_READWRITE);
    std::memset(two + 4096, 0x5a, 4096);
    check(read(p + 4092) == KILN_OK && v == kData, "...committed again: reads");
    VirtualProtect(two + 4096, 4096, PAGE_READWRITE | PAGE_GUARD, &was);
    check(read(p + 4092) == KILN_ERR_NOT_FOUND && v == kAsWas && guarded(p + 4096),
          "...its second page a guard page since: refused, nothing copied, PAGE_GUARD kept");
    VirtualProtect(two + 4096, 4096, PAGE_READWRITE, &was);
    // fix-read-perf: pages outside the working set (trimmed) are asked of VirtualQuery; one that turned guard while it was
    // out is refused like any other
    SetProcessWorkingSetSize(GetCurrentProcess(), static_cast<SIZE_T>(-1), static_cast<SIZE_T>(-1));
    check(read(p + 8) == KILN_OK && v == kData, "after a working-set trim: reads");
    SetProcessWorkingSetSize(GetCurrentProcess(), static_cast<SIZE_T>(-1), static_cast<SIZE_T>(-1));
    VirtualProtect(two, 4096, PAGE_READWRITE | PAGE_GUARD, &was);
    check(read(p + 8) == KILN_ERR_NOT_FOUND && v == kAsWas && guarded(p), "...a trimmed page made a guard page since: refused, PAGE_GUARD kept");
    VirtualProtect(two, 4096, PAGE_READWRITE, &was);
    check(read(p + 8) == KILN_OK && v == kData, "...readable again: reads");
    // the page's protection now names the class: made executable since, it is another module's (JIT), still readable
    VirtualProtect(two, 4096, PAGE_EXECUTE_READ, &was);
    check(kiln::hooks::raw_classify(p + 8, 8) == KILN_GATE_RAW_OTHER_IMAGE && read(p + 8) == KILN_OK && v == kData,
          "made executable since: another module's, read");
    VirtualProtect(two, 4096, PAGE_READWRITE, &was);
    check(kiln::hooks::raw_classify(p + 8, 8) == KILN_GATE_RAW_GAME_DATA, "...read/write again: game data");
    // freed since, then its addresses taken by a guard page (an allocation's addresses used again: a new thread's stack)
    VirtualFree(two, 0, MEM_RELEASE);
    check(read(p + 8) == KILN_ERR_NOT_FOUND && v == kAsWas, "freed since: refused, nothing copied");
    auto* again = static_cast<uint8_t*>(VirtualAlloc(two, 8192, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE | PAGE_GUARD));
    if (again == two)
        check(read(p + 8) == KILN_ERR_NOT_FOUND && v == kAsWas && guarded(p) && read(p + 4100) == KILN_ERR_NOT_FOUND && guarded(p + 4096),
              "...its addresses a guard page now: refused, PAGE_GUARD kept on both pages");
    else
        check(true, "...its addresses a guard page now: not checked (the address was taken meanwhile)");
    if (again) VirtualFree(again, 0, MEM_RELEASE);
}

// fix-read-perf: a region split by a protection change after reads saw it whole, and reads across a region boundary
void test_read_regions() {
    auto* r = static_cast<uint8_t*>(VirtualAlloc(nullptr, 3 * 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
    const auto p = reinterpret_cast<uintptr_t>(r);
    std::memset(r, 0x5a, 3 * 4096);
    const KilnOwner o = kiln::reg::owner_create("mod:regions");
    constexpr uint64_t kAsWas = 0xeeeeeeeeeeeeeeeeull, kData = 0x5a5a5a5a5a5a5a5aull;
    uint64_t v = 0;
    auto read = [&](uintptr_t a) {
        v = kAsWas;
        return H->read_owned(o, a, &v, 8);
    };
    check(read(p + 8) == KILN_OK && read(p + 4096 + 8) == KILN_OK && read(p + 2 * 4096 + 8) == KILN_OK && v == kData,
          "three pages of one region read");
    DWORD was = 0;
    VirtualProtect(r + 4096, 4096, PAGE_NOACCESS, &was);  // one region becomes three
    check(read(p + 8) == KILN_OK && v == kData && read(p + 2 * 4096 + 8) == KILN_OK && v == kData,
          "its middle page made no-access since: the first and last pages still read");
    check(read(p + 4096 + 8) == KILN_ERR_NOT_FOUND && v == kAsWas, "...the middle page is refused, nothing copied");
    check(read(p + 4092) == KILN_ERR_NOT_FOUND && v == kAsWas && read(p + 2 * 4096 - 4) == KILN_ERR_NOT_FOUND && v == kAsWas,
          "...a read running into it from either side is refused, nothing copied");
    VirtualProtect(r + 4096, 4096, PAGE_READONLY, &was);  // read/write, read-only, read/write: three readable regions
    check(read(p + 4092) == KILN_OK && v == kData && read(p + 2 * 4096 - 4) == KILN_OK && v == kData,
          "read-only now: reads across both region boundaries");
    // another thread's stack guard page: never touched
    std::atomic<uintptr_t> guard_page{0};
    std::atomic<bool> done{false};
    std::thread t([&] {
        const auto* tib = reinterpret_cast<const NT_TIB*>(NtCurrentTeb());
        guard_page = reinterpret_cast<uintptr_t>(tib->StackLimit) - 4096;
        while (!done) Sleep(1);
    });
    while (!guard_page) Sleep(1);
    auto guard_now = [&] {
        MEMORY_BASIC_INFORMATION m{};
        return VirtualQuery(reinterpret_cast<const void*>(guard_page.load()), &m, sizeof m) && (m.Protect & PAGE_GUARD);
    };
    if (guard_now())
        check(read(guard_page + 8) == KILN_ERR_NOT_FOUND && v == kAsWas && read(guard_page + 8) == KILN_ERR_NOT_FOUND && guard_now(),
              "another thread's stack guard page: refused twice, its PAGE_GUARD kept");
    else
        check(true, "another thread's stack guard page: not checked (no guard page below its stack limit here)");
    done = true;
    t.join();
    VirtualFree(r, 0, MEM_RELEASE);
}

// fix-read-perf: a read of game data costs the same anywhere in a large uniform region. dev.32's VirtualQuery per read
// walked the region from the read to its end: 0.55 ms at the start of a 344 MB one on Windows (HadToRegister's item data,
// 5 FPS), 5-10 µs under Wine. Budget: 20 µs a read on Windows, 100 µs under Wine (a loaded build machine), and the start no
// dearer than the end, 2x plus 2 µs (under Wine a short run is asked of VirtualQuery, about half QueryWorkingSetEx's cost;
// dev.32 under Wine: 5.4 µs at the start, 0.8 µs at the end). Reads at the start, middle and end, best of five batches.
void test_read_cost_large() {
    const bool wine = GetProcAddress(GetModuleHandleW(L"ntdll.dll"), "wine_get_version") != nullptr;
    const size_t size = size_t{344} << 20;
    auto* r = static_cast<uint8_t*>(VirtualAlloc(nullptr, size, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
    if (!r) return check(false, "a 344 MB region for the read cost");
    for (size_t off = 0; off < size; off += 4096) r[off] = static_cast<uint8_t>(off >> 12);
    DWORD was = 0;
    VirtualProtect(r, size, PAGE_READONLY, &was);  // one uniform region, as the game's item data
    const auto p = reinterpret_cast<uintptr_t>(r);
    const KilnOwner o = kiln::reg::owner_create("mod:large");
    turn();
    uint64_t v = 0;
    auto per_read = [&](uintptr_t at) {
        double best = 1e18;
        for (int batch = 0; batch < 5; ++batch) {
            LARGE_INTEGER fq, a, b;
            QueryPerformanceFrequency(&fq);
            QueryPerformanceCounter(&a);
            for (int i = 0; i < 200; ++i) H->read_owned(o, at + (i % 16) * 8, &v, 8);
            QueryPerformanceCounter(&b);
            best = std::min(best, 1e9 * static_cast<double>(b.QuadPart - a.QuadPart) / static_cast<double>(fq.QuadPart) / 200);
        }
        return best;
    };
    const uintptr_t start = p + 64, middle = p + size / 2 + 64, end = p + size - 4096 + 64;
    bool ok = H->read_owned(o, start, &v, 8) == KILN_OK && H->read_owned(o, middle, &v, 8) == KILN_OK && H->read_owned(o, end, &v, 8) == KILN_OK;
    const double s = per_read(start), m = per_read(middle), e = per_read(end);
    char line[300];
    std::snprintf(line, sizeof line, "%s: %.0f ns at the start of a 344 MB read-only region, %.0f ns in the middle, %.0f ns at the end",
                  wine ? "Wine" : "Windows", s, m, e);
    const double budget = wine ? 100000 : 20000;
    check(ok && s < budget && m < budget && e < budget, "read_owned in a large uniform region stays within its budget", line);
    check(s < 2 * e + 2000 && m < 2 * e + 2000, "...and costs the same at its start as at its end", line);
    // The same thread also reads 24 other allocations in turn (a mod following pointers into the heap). What the thread
    // remembers about the region must stay while it keeps reading there: forgotten, its next read pays VirtualQuery's walk
    // again (a first-in-first-out list of 16 forgot it after any 16 other allocations: about 31 µs a read on average on
    // Windows). Budget: 10 µs a read of the region on Windows, 100 µs under Wine; best of five batches of 320 rounds.
    std::vector<uint8_t*> others;
    for (int i = 0; i < 24; ++i)
        if (auto* x = static_cast<uint8_t*>(VirtualAlloc(nullptr, 65536, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE))) x[64] = 1, others.push_back(x);
    double mixed = 1e18;
    LARGE_INTEGER fq;
    QueryPerformanceFrequency(&fq);
    for (int batch = 0; batch < 5 && others.size() == 24; ++batch) {
        LONGLONG ticks = 0;
        for (int i = 0; i < 320; ++i) {
            LARGE_INTEGER a, b;
            QueryPerformanceCounter(&a);
            H->read_owned(o, start + (i % 16) * 8, &v, 8);
            QueryPerformanceCounter(&b);
            ticks += b.QuadPart - a.QuadPart;
            H->read_owned(o, reinterpret_cast<uintptr_t>(others[i % others.size()]) + 64, &v, 8);
        }
        mixed = std::min(mixed, 1e9 * static_cast<double>(ticks) / static_cast<double>(fq.QuadPart) / 320);
    }
    std::snprintf(line, sizeof line, "%s: %.0f ns a read at the start of the 344 MB region, between reads of 24 other allocations",
                  wine ? "Wine" : "Windows", mixed);
    check(others.size() == 24 && mixed < (wine ? 100000 : 10000),
          "...and stays within its budget while the thread reads 24 other allocations in turn", line);
    for (uint8_t* x : others) VirtualFree(x, 0, MEM_RELEASE);
    VirtualFree(r, 0, MEM_RELEASE);
}

// ---- module-unload (0.2.0-dev.32.2): Kiln's module table forgets a DLL that unloads ----------------------------------------
// this thread's access and guard-page faults (the guarded copy still handles them): a read that touches nothing has none
std::atomic<DWORD> g_fault_thread{0};
std::atomic<int> g_faults{0};
LONG CALLBACK count_faults(EXCEPTION_POINTERS* e) {
    const DWORD c = e->ExceptionRecord->ExceptionCode;
    if (GetCurrentThreadId() == g_fault_thread.load() && (c == EXCEPTION_ACCESS_VIOLATION || c == STATUS_GUARD_PAGE_VIOLATION)) ++g_faults;
    return EXCEPTION_CONTINUE_SEARCH;
}
// The loader tells the unload before it unmaps the image (DllMain's detach, the notification, the unmap): another
// notification callback, registered after Kiln's, runs in that window and classifies the image and calls KilnApi.world from
// its code (each would add the module to the table again before 0.2.0-dev.32.2's tombstone). review-mu: the image is
// tombstoned then, so only the queried readable run of it may answer: a guard or no-access page in it is never touched
struct UnloadWindow {
    uintptr_t base = 0, code = 0;
    bool told = false, mapped = false;
    uint32_t cls = 0;
    KilnOwner owner = 0;
    bool guard_refused = false, crossing_refused = false, noaccess_refused = false;
};
UnloadWindow g_window;
void CALLBACK on_test_unload(ULONG reason, const void* data, void*) {
    struct Notice {  // LDR_DLL_UNLOADED_NOTIFICATION_DATA
        ULONG flags;
        const void* full_name;
        const void* base_name;
        void* base;
        ULONG size;
    };
    const auto* d = static_cast<const Notice*>(data);
    if (reason != 2 || !d || reinterpret_cast<uintptr_t>(d->base) != g_window.base) return;
    MEMORY_BASIC_INFORMATION m{};
    g_window.told = true;
    g_window.mapped = VirtualQuery(d->base, &m, sizeof m) && m.State == MEM_COMMIT && m.Type == MEM_IMAGE;
    g_window.cls = kiln::hooks::raw_classify(g_window.code, 8);
    kiln::hooks::native_world(reinterpret_cast<const void*>(g_window.code), KILN_WORLD_SERVER);
    // The tombstoned image is still mapped. Only its current readable run may answer, not SizeOfImage: a guard or
    // no-access page in it must not be touched, including when a read starts on the readable page just before it.
    const uintptr_t page = g_window.code & ~uintptr_t{4095};
    DWORD was = 0, ignored = 0;
    constexpr uint64_t kAsWas = 0xeeeeeeeeeeeeeeeeull;
    auto refused = [&](uintptr_t a) {
        uint64_t v = kAsWas;
        const int faults = g_faults.load();
        const uint32_t cls = kiln::hooks::raw_classify(a, 8);
        const KilnResult rc = H->read_owned(g_window.owner, a, &v, 8);
        return cls == KILN_GATE_RAW_UNMAPPED && rc == KILN_ERR_NOT_FOUND && v == kAsWas && g_faults == faults;
    };
    if (VirtualProtect(reinterpret_cast<void*>(page), 4096, PAGE_EXECUTE_READ | PAGE_GUARD, &was)) {
        const bool no_touch = refused(g_window.code);
        VirtualQuery(reinterpret_cast<void*>(page), &m, sizeof m);
        g_window.guard_refused = no_touch && (m.Protect & PAGE_GUARD);
        VirtualProtect(reinterpret_cast<void*>(page), 4096, PAGE_EXECUTE_READ | PAGE_GUARD, &ignored);
        const bool no_crossing = page > g_window.base && refused(page - 4);
        VirtualQuery(reinterpret_cast<void*>(page), &m, sizeof m);
        g_window.crossing_refused = no_crossing && (m.Protect & PAGE_GUARD);
        VirtualProtect(reinterpret_cast<void*>(page), 4096, PAGE_NOACCESS, &ignored);
        g_window.noaccess_refused = refused(g_window.code);
        VirtualProtect(reinterpret_cast<void*>(page), 4096, was, &ignored);
    }
}

// gate-unload-mod.dll loaded, read (its image in the module table, and module_caller's memory), freed: between the
// notification and the unmap a guard or no-access page of its image is refused untouched, also by a read that starts on
// the readable page before it (review-mu); its old range is asked of the system after FreeLibrary (unmapped: refused
// without a fault; guard pages there: refused, PAGE_GUARD kept; private memory there: game data, read), and KilnApi.world
// from code there now is not the gone module's
void test_module_unload() {
    const Mod dll = load_mod(L"gate-unload-mod.dll");
    if (!dll.h || !dll.code) return check(false, "gate-unload-mod.dll loads");
    const auto base = reinterpret_cast<uintptr_t>(dll.h);
    const auto code = reinterpret_cast<uintptr_t>(dll.code());
    const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
    const size_t size = reinterpret_cast<const IMAGE_NT_HEADERS64*>(base + dos->e_lfanew)->OptionalHeader.SizeOfImage;
    const KilnOwner o = kiln::reg::owner_create("mod:unload-reader");
    constexpr uint64_t kAsWas = 0xeeeeeeeeeeeeeeeeull;
    uint64_t v = 0;
    check(kiln::hooks::raw_classify(code, 8) == KILN_GATE_RAW_OTHER_IMAGE && H->read_owned(o, code, &v, 8) == KILN_OK,
          "a DLL's code: another module's image, read (kept in the module table)");
    uint32_t r = 0;
    dll.read(H, reinterpret_cast<uintptr_t>(&g_data_var), &r, 4);
    kiln::hooks::native_world(reinterpret_cast<const void*>(code), KILN_WORLD_SERVER);  // this thread remembers the DLL
    using Callback = void(CALLBACK*)(ULONG, const void*, void*);
    using Register = LONG(NTAPI*)(ULONG, Callback, void*, void**);
    using Unregister = LONG(NTAPI*)(void*);
    const HMODULE ntdll = GetModuleHandleW(L"ntdll.dll");
    const auto reg = reinterpret_cast<Register>(GetProcAddress(ntdll, "LdrRegisterDllNotification"));
    const auto unreg = reinterpret_cast<Unregister>(GetProcAddress(ntdll, "LdrUnregisterDllNotification"));
    void* cookie = nullptr;
    g_window = UnloadWindow{base, code};
    g_window.owner = o;
    void* veh = AddVectoredExceptionHandler(1, &count_faults);
    g_fault_thread = GetCurrentThreadId();
    g_faults = 0;
    const bool watching = reg && unreg && reg(0, &on_test_unload, nullptr, &cookie) >= 0;
    FreeLibrary(dll.h);
    if (watching) unreg(cookie);
    MEMORY_BASIC_INFORMATION mbi{};
    if (!VirtualQuery(reinterpret_cast<const void*>(base), &mbi, sizeof mbi) || mbi.State != MEM_FREE) {
        RemoveVectoredExceptionHandler(veh);
        return check(false, "FreeLibrary unmapped gate-unload-mod.dll");
    }
    char line[200];
    std::snprintf(line, sizeof line, "told %d, still mapped %d, class %u", g_window.told, g_window.mapped, g_window.cls);
    check(watching && g_window.told && g_window.mapped && g_window.cls == KILN_GATE_RAW_OTHER_IMAGE,
          "the loader tells the unload while the image is still mapped; a classification then: another module's image", line);
    check(g_window.guard_refused, "in the unload window: an image guard page is refused without a fault, PAGE_GUARD kept");
    check(g_window.crossing_refused, "...a read crossing from a readable image page into the guard is refused without touching it");
    check(g_window.noaccess_refused, "...a no-access image page is refused without a fault");
    // its old range now: asked, never the table's
    g_faults = 0;
    auto read = [&] {
        v = kAsWas;
        return H->read_owned(o, code, &v, 8);
    };
    auto guarded = [](uintptr_t a) {
        MEMORY_BASIC_INFORMATION m{};
        return VirtualQuery(reinterpret_cast<const void*>(a), &m, sizeof m) && (m.Protect & PAGE_GUARD);
    };
    check(kiln::hooks::raw_classify(code, 8) == KILN_GATE_RAW_UNMAPPED, "after FreeLibrary its old range is unmapped (asked of the system)");
    check(read() == KILN_ERR_NOT_FOUND && v == kAsWas && g_faults == 0, "...a read there is refused without a fault");
    auto* at = reinterpret_cast<void*>(base);
    if (void* g = VirtualAlloc(at, size, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE | PAGE_GUARD); g == at) {
        check(read() == KILN_ERR_NOT_FOUND && v == kAsWas && guarded(code) && g_faults == 0,
              "...its addresses guard pages now: refused, PAGE_GUARD kept, never touched");
        VirtualFree(g, 0, MEM_RELEASE);
    } else {
        if (g) VirtualFree(g, 0, MEM_RELEASE);
        check(true, "...its addresses guard pages now: not checked (the address was taken meanwhile)");
    }
    if (auto* p = static_cast<uint8_t*>(VirtualAlloc(at, size, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE)); p == at) {
        std::memset(p, 0x5a, size);
        check(kiln::hooks::raw_classify(code, 8) == KILN_GATE_RAW_GAME_DATA && read() == KILN_OK && v == 0x5a5a5a5a5a5a5a5aull && g_faults == 0,
              "...private memory there now: game data, read");
        DWORD was = 0;
        VirtualProtect(p, size, PAGE_EXECUTE_READ, &was);  // JIT code there now
        for (int i = 0; i < 3; ++i) kiln::hooks::native_world(reinterpret_cast<const void*>(code), KILN_WORLD_SERVER);
        VirtualFree(p, 0, MEM_RELEASE);
        kiln::hooks::write_map("test");
        std::string last;
        {
            std::lock_guard lock(g_map_mutex);
            if (!g_map_writes.empty()) last = g_map_writes.back();
        }
        last.erase(std::remove_if(last.begin(), last.end(), [](char ch) { return ch == ' ' || ch == '\n' || ch == '\r'; }), last.end());
        const size_t at_row = last.find("\"who\":\"hooks:gate-unload-mod.dll\"");
        const std::string row = at_row == std::string::npos ? std::string() : last.substr(at_row, last.find('}', at_row) - at_row);
        check(has(row, "\"worlds\":2"), "...KilnApi.world from code there now is not counted as the gone DLL's (2: before, and in the window)", row);
    } else {
        if (p) VirtualFree(p, 0, MEM_RELEASE);
        check(true, "...private memory there now: not checked (the address was taken meanwhile)");
    }
    RemoveVectoredExceptionHandler(veh);
}

// review: an image mapped without the loader (no module load notification) where a private allocation this thread
// classified was. Its pages are shared, and a shared page of private memory answers game data only when it is in no image
// now (Windows' page combining shares private pages too): this one is asked of VirtualQuery, another module's image.
void test_image_over_private() {
    auto* r = static_cast<uint8_t*>(VirtualAlloc(nullptr, 1 << 20, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
    const auto p = reinterpret_cast<uintptr_t>(r);
    r[8] = 1;
    check(kiln::hooks::raw_classify(p + 8, 8) == KILN_GATE_RAW_GAME_DATA, "a private allocation: game data");
    VirtualFree(r, 0, MEM_RELEASE);
    wchar_t path[MAX_PATH];
    const UINT n = GetSystemDirectoryW(path, MAX_PATH);
    wcscpy_s(path + n, MAX_PATH - n, L"\\msimg32.dll");
    HANDLE f = CreateFileW(path, GENERIC_READ | GENERIC_EXECUTE, FILE_SHARE_READ, nullptr, OPEN_EXISTING, 0, nullptr);
    HANDLE s = f != INVALID_HANDLE_VALUE ? CreateFileMappingW(f, nullptr, PAGE_READONLY | SEC_IMAGE, 0, 0, nullptr) : nullptr;
    void* v = s ? MapViewOfFileEx(s, FILE_MAP_READ, 0, 0, 0, r) : nullptr;
    if (v == r) {
        volatile uint8_t sink = r[8];  // in the working set: valid, shared (an image page)
        (void)sink;
        check(kiln::hooks::raw_classify(p + 8, 8) == KILN_GATE_RAW_OTHER_IMAGE,
              "...an image mapped there since, without the loader: another module's image");
    } else {
        check(true, "...an image mapped there since, without the loader: not checked (the address was taken meanwhile)");
    }
    if (v) UnmapViewOfFile(v);
    if (s) CloseHandle(s);
    if (f != INVALID_HANDLE_VALUE) CloseHandle(f);
}

// Codex R3-01: a readable source and a destination that cannot be written (a read-only page): the read's normal refusal,
// 31.33's KILN_ERR_NOT_FOUND through kiln.hooks read_owned and KILN_ERR_UNAVAILABLE through kiln.gate raw_read (whose table
// has no exception handler: the fault used to leave it), for a read through the stack's bounce buffer and the heap's
void test_read_destination() {
    auto* src = static_cast<uint8_t*>(VirtualAlloc(nullptr, 8192, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
    auto* dst = static_cast<uint8_t*>(VirtualAlloc(nullptr, 8192, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
    const auto s = reinterpret_cast<uintptr_t>(src);
    std::memset(src, 0x5a, 8192);
    std::memset(dst, 0xee, 8192);
    DWORD was = 0;
    VirtualProtect(dst, 8192, PAGE_READONLY, &was);
    const KilnOwner o = kiln::reg::owner_create("mod:reader-ro");
    const KilnGateApi* g = kiln::gate::table();
    check(H->read_owned(o, s + 8, dst, 8) == KILN_ERR_NOT_FOUND, "read_owned into a read-only destination: KILN_ERR_NOT_FOUND");
    check(H->read_owned(o, s, dst + 4096, 4096) == KILN_ERR_NOT_FOUND, "...4 KiB (the heap's bounce buffer) too");
    check(g->raw_read(o, KilnStr{nullptr, 0}, s + 8, dst, 8) == KILN_ERR_UNAVAILABLE,
          "kiln.gate raw_read into it: KILN_ERR_UNAVAILABLE, no fault out of the table");
    check(g->raw_read(o, KilnStr{nullptr, 0}, s, dst + 4096, 4096) == KILN_ERR_UNAVAILABLE, "...4 KiB too");
    check(!log_has("read_owned failed"), "...none of them reached kiln.hooks' exception guard (KILN_ERR_INTERNAL)");
    VirtualProtect(dst, 8192, PAGE_READWRITE, &was);
    check(std::all_of(dst, dst + 8192, [](uint8_t x) { return x == 0xee; }), "the read-only destination holds what it held");
    uint64_t v = 0;
    check(H->read_owned(o, s + 8, &v, 8) == KILN_OK && v == 0x5a5a5a5a5a5a5a5aull, "the same read into a writable destination answers");
    VirtualFree(dst, 0, MEM_RELEASE);
    VirtualFree(src, 0, MEM_RELEASE);
}

void test_patches(const Mod& mod) {
    auto* code = static_cast<uint8_t*>(VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READ));
    const auto p = reinterpret_cast<uintptr_t>(code);
    const KilnOwner o = kiln::reg::owner_create("native:patcher");
    const uint8_t nop[2] = {0x90, 0x90};
    KilnHandle h1 = 0, h2 = 0;
    check(mod.patch(H, o, p, nop, 2, &h1) == KILN_OK && code[0] == 0x90 && h1, "the old patch lands now and gives its handle");
    mod.patch(H, o, p + 8, nop, 2, &h2);
    turn();
    check(has(report(), "{\"ref\":\"" + addr(p, 2) + "\",\"kind\":\"patch\",\"who\":\"patcher\""), "it is the owner's raw patch");
    check(H->unpatch(h1) == KILN_OK && code[0] == 0, "unpatch restores it as before");
    turn();
    check(has(report(), "\"outcome\":\"unpatched\""), "...and its raw entry closes, unpatched");
    const uint8_t lower[2] = {0x11, 0x11}, upper[2] = {0x22, 0x22};
    KilnHandle h3 = 0, h4 = 0;
    check(mod.patch(H, o, p + 16, lower, 2, &h3) == KILN_OK && mod.patch(H, o, p + 16, upper, 2, &h4) == KILN_OK && code[16] == 0x22,
          "a second patch of the same bytes by the same owner");
    check(H->revoke_owner(o) == KILN_OK && code[8] == 0, "revoke_owner restores the rest");
    check(code[16] == 0 && code[17] == 0, "...newest first: the bytes from before both patches, not the first one's");
    turn();
    check(has(report(), "\"outcome\":\"restored\""), "...closed, restored");
    // a RAW_PATCH of game code through kiln.gate (a generation-1 owner): restored when its owner retires
    const KilnOwner g = kiln::reg::owner_create("mod:new");
    const auto target = reinterpret_cast<uintptr_t>(&game_code);
    const uint8_t was = *reinterpret_cast<const uint8_t*>(target);
    const std::string ref = addr(target, 1);
    KilnGateWrite gw{};
    gw.size = sizeof gw;
    gw.kind = KILN_GATE_RAW_PATCH;
    gw.ref = KilnStr{ref.data(), ref.size()};
    gw.value.type = KILN_CV_INT;
    gw.value.i = 0xc3;
    uint64_t t = 0;
    kiln::gate::table()->write(g, &gw, &t);
    KilnGateResult r{};
    r.size = sizeof r;
    kiln::gate::table()->result(t, &r);
    check(r.outcome == KILN_GATE_APPLIED && *reinterpret_cast<const uint8_t*>(target) == 0xc3,
          "kiln.gate RAW_PATCH of game code: applied at once by the back-end", r.reason);
    kiln::reg::owner_revoke(g);
    check(*reinterpret_cast<const uint8_t*>(target) == was, "its owner retired: the back-end restores the patch");
    turn();
    check(has(report(), "\"kind\":\"patch\",\"who\":\"new\",\"generation\":1,\"class\":\"code\",\"outcome\":\"restored\""),
          "...reported restored");
    VirtualFree(code, 0, MEM_RELEASE);
}

void test_views_report(const Mod& mod) {
    uintptr_t a = 0;
    check(kiln::hooks::native_symbol(mod.code(), "test/counter", &a) == KILN_OK && a == g_counter, "symbol: the same answer");
    int64_t c = 0;
    check(kiln::hooks::native_constant(mod.code(), "test/size", &c) == KILN_OK && c == 42, "constant: the same answer");
    check(kiln::hooks::native_singleton(mod.code(), 0x1000, "ServerPlayers") == 0x2000 && kiln::hooks::native_server_world(mod.code()) == 0x1000,
          "singleton and server_world: the same answers");
    check(kiln::hooks::native_world(mod.code(), KILN_WORLD_SERVER) == 0x1000 && kiln::hooks::native_world(mod.code(), KILN_WORLD_CLIENT) == 0,
          "world(kind) and kiln.client's client_world: the same answers");
    kiln::hooks::write_map("test");
    std::string last;
    {
        std::lock_guard lock(g_map_mutex);
        if (!g_map_writes.empty()) last = g_map_writes.back();
    }
    last.erase(std::remove_if(last.begin(), last.end(), [](char ch) { return ch == ' ' || ch == '\n' || ch == '\r'; }), last.end());
    check(has(last, "\"nativeTier\"") && has(last, "\"who\":\"hooks:gate-native-mod.dll\"") && has(last, "\"symbols\":2") &&
              has(last, "\"singletons\":1") && has(last, "\"worlds\":3"),
          "hooks.json nativeTier: the module, its reads, writes, symbol, singleton and world lookups", last.substr(0, 800));
    check(!has(last, "kiln-gate-own.dll"), "...never Kiln's own modules");
}

// ---- G14 (D13): a module outside Kiln that hooks over one of Kiln's detours is named in kiln.gate's report (loaders[]) as
// an outside loader, best effort, by the hook check at boot end ----
__declspec(noinline) int outside_target(int x) {
    volatile int y = x;
    for (int i = 0; i < 3; ++i) y = y * 3 + i;
    return y;
}
int (*g_outside_orig)(int) = nullptr;
int outside_detour(int x) { return g_outside_orig(x); }
uint8_t* near_alloc(const void* where, size_t n) {
    const uintptr_t base = reinterpret_cast<uintptr_t>(where) & ~uintptr_t{0xFFFF};
    for (uintptr_t d = 0x10000; d < 0x70000000; d += 0x10000)
        for (int dir = 0; dir < 2; ++dir) {
            void* p = VirtualAlloc(reinterpret_cast<void*>(dir ? base + d : base - d), n, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
            if (p) return static_cast<uint8_t*>(p);
        }
    return nullptr;
}
// before boot end: Kiln's detour on outside_target, then another module's jump over it (E9 to a relay, the relay to
// gate-native-mod.dll's code: the module the hook check names)
void hook_over_kiln(const Mod& mod) {
    const KilnOwner o = kiln::reg::owner_create("mod:outside-test");
    KilnHookOrder order{};
    order.size = sizeof order;
    order.label = KilnStr{"t/outside", 9};
    auto* f = reinterpret_cast<uint8_t*>(&outside_target);
    check(H->raw_detour(o, reinterpret_cast<uintptr_t>(f), &order, reinterpret_cast<void*>(&outside_detour), reinterpret_cast<void**>(&g_outside_orig),
                        nullptr) == KILN_OK,
          "outside hookers: Kiln's detour on a function");
    uint8_t* relay = near_alloc(f, 0x1000);
    if (!relay) return check(false, "outside hookers: a relay page near the function");
    relay[0] = 0xFF, relay[1] = 0x25;  // jmp [rip+0] -> gate-native-mod.dll
    std::memset(relay + 2, 0, 4);
    const uint64_t to = reinterpret_cast<uint64_t>(mod.code());
    std::memcpy(relay + 6, &to, 8);
    DWORD old = 0;
    VirtualProtect(f, 16, PAGE_EXECUTE_READWRITE, &old);
    f[0] = 0xE9;
    const int32_t rel = static_cast<int32_t>(relay - (f + 5));
    std::memcpy(f + 1, &rel, 4);
    FlushInstructionCache(GetCurrentProcess(), f, 16);
}
void test_outside_hookers() {
    const std::string rep = report();
    check(has(rep, R"("loader":"gate-native-mod.dll","how":"outside","bestEffort":true)") && has(rep, "hooks over Kiln's detour"),
          "outside hookers: the module hooking over Kiln's detour is an outside, best-effort loader in kiln.gate's report", rep.substr(std::min(rep.find("\"loaders\""), rep.size())));
}

// the Native tier's cost (printed, loosely bounded: Wine on a loaded build machine): an old read and write through the
// tier against the plain bodies, read_owned, and a Gate turn recording 1,000 noted writes
// The Native tier's cost, run twice: before any module unloaded, and after test_module_unload left a tombstone live
// (review-mu: a lookup that finds a module in the table, a "table hit", must not pay for live tombstones). Table hits:
// raw_classify and read_owned in a DLL's image, KilnApi.world from two modules in turn (each call misses the thread's
// memory of its last module and asks the table).
struct Cost {
    double image_classify = 0, image_read = 0, world_two = 0;
};
Cost g_cost_before;
void test_cost(const Mod& mod, const Mod& own, const Mod& plug, bool after_unload) {
    auto* page = static_cast<uint8_t*>(VirtualAlloc(nullptr, 4096 * 4, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
    const auto p = reinterpret_cast<uintptr_t>(page);
    static const KilnOwner o = kiln::reg::owner_create("mod:old");
    auto ns = [](auto&& f, int n) {
        LARGE_INTEGER fq, a, b;
        QueryPerformanceFrequency(&fq);
        QueryPerformanceCounter(&a);
        for (int i = 0; i < n; ++i) f(i);
        QueryPerformanceCounter(&b);
        return 1e9 * static_cast<double>(b.QuadPart - a.QuadPart) / static_cast<double>(fq.QuadPart) / n;
    };
    uint32_t v = 0;
    const double plain_read = ns([&](int i) { own.read(H, p + (i % 1000) * 4, &v, 4); }, 20000);
    const double tier_read = ns([&](int i) { mod.read(H, p + (i % 1000) * 4, &v, 4); }, 20000);
    const double owned_read = ns([&](int i) { H->read_owned(o, p + (i % 1000) * 4, &v, 4); }, 20000);
    turn();  // a new step: the frame budget counts per step
    const double plain_write = ns([&](int i) { const uint32_t x = i; own.write(H, p + (i % 1000) * 4, &x, 4); }, 1000);
    const double tier_write = ns([&](int i) { const uint32_t x = i; mod.write(H, p + 4096 + (i % 1000) * 4, &x, 4); }, 1000);
    LARGE_INTEGER fq, a, b;
    QueryPerformanceFrequency(&fq);
    QueryPerformanceCounter(&a);
    turn();  // records the 1,000 noted writes
    QueryPerformanceCounter(&b);
    const double turn_us = 1e6 * static_cast<double>(b.QuadPart - a.QuadPart) / static_cast<double>(fq.QuadPart);
    // fix-read-perf: KilnApi.world from code outside any module (a managed mod's JIT code) and the same through a module
    auto* jit = static_cast<uint8_t*>(VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READ));
    const double world_jit = ns([&](int) { kiln::hooks::native_world(jit + 16, KILN_WORLD_SERVER); }, 20000);
    const double world_mod = ns([&](int) { kiln::hooks::native_world(mod.code(), KILN_WORLD_SERVER); }, 20000);
    VirtualFree(jit, 0, MEM_RELEASE);
    // table hits
    const auto code = reinterpret_cast<uintptr_t>(mod.code());
    uint64_t w = 0;
    Cost c;
    c.image_classify = ns([&](int i) { kiln::hooks::raw_classify(code + (i % 32) * 8, 8); }, 20000);
    c.image_read = ns([&](int i) { H->read_owned(o, code + (i % 32) * 8, &w, 8); }, 20000);
    c.world_two = ns([&](int i) { kiln::hooks::native_world(i % 2 ? plug.code() : mod.code(), KILN_WORLD_SERVER); }, 20000);
    char line[700];
    std::snprintf(line, sizeof line,
                  "old read: %.0f ns plain, %.0f ns through the tier; read_owned %.0f ns; old write: %.0f ns plain, %.0f ns "
                  "through the tier; the turn recording 1,000 noted writes: %.0f us; KilnApi.world %.0f ns from JIT code, %.0f ns "
                  "from a module; table hits (%zu tombstones live): raw_classify in a DLL's image %.0f ns, read_owned there %.0f ns, "
                  "KilnApi.world from two modules in turn %.0f ns",
                  plain_read, tier_read, owned_read, plain_write, tier_write, turn_us, world_jit, world_mod,
                  kiln::hooks::module_tombstones(), c.image_classify, c.image_read, c.world_two);
    if (!after_unload) {
        g_cost_before = c;
        check(tier_read < 200000 && tier_write < 200000 && kiln::hooks::module_tombstones() == 0, "the Native tier's cost", line);
    } else {
        const Cost& b0 = g_cost_before;
        check(tier_read < 200000 && tier_write < 200000 && kiln::hooks::module_tombstones() > 0 &&
                  c.image_classify < 2 * b0.image_classify + 50 && c.image_read < 2 * b0.image_read + 50 &&
                  c.world_two < 2 * b0.world_two + 50,
              "...after an unload (a tombstone live): table hits cost what they did", line);
    }
    VirtualFree(page, 0, MEM_RELEASE);
}

// ---- Live kiln.gate.functions end-to-end test under Wine (real safetyhook, kiln_hk_typed, kiln_hk_mid, SEH) ---------

extern "C" int64_t gf_asm_tap_target(int64_t x);
extern "C" int64_t gf_asm_tap_check_xmm6(int64_t x, void* out_xmm6);
extern "C" unsigned char gf_asm_tap_site[];
__asm__(
    ".intel_syntax noprefix\n"
    ".text\n"
    ".balign 32, 0xCC\n"
    ".globl gf_asm_tap_target\n.def gf_asm_tap_target; .scl 2; .type 32; .endef\n"
    "gf_asm_tap_target:\n"
    "  mov rax, rcx\n"
    "  mov r10d, 0x100\n"
    "  nop\n  nop\n  nop\n  nop\n  nop\n  nop\n  nop\n  nop\n"
    ".globl gf_asm_tap_site\n"
    "gf_asm_tap_site:\n"
    "  add rax, 10\n"
    "  add rax, r10\n"
    "  nop\n  nop\n  nop\n  nop\n  nop\n  nop\n  nop\n  nop\n  nop\n  nop\n  nop\n  nop\n"
    "  ret\n"
    "  .balign 32, 0xCC\n"
    ".globl gf_asm_tap_check_xmm6\n.def gf_asm_tap_check_xmm6; .scl 2; .type 32; .endef\n"
    "gf_asm_tap_check_xmm6:\n"
    "  sub rsp, 0x38\n"
    "  movdqu [rsp+0x20], xmm6\n"
    "  mov rax, 0x1122334455667788\n"
    "  mov qword ptr [rsp+0x10], rax\n"
    "  mov rax, 0x99AABBCCDDEEFF00\n"
    "  mov qword ptr [rsp+0x18], rax\n"
    "  movdqu xmm6, [rsp+0x10]\n"
    "  mov [rsp+0x08], rdx\n"
    "  call gf_asm_tap_target\n"
    "  mov rdx, [rsp+0x08]\n"
    "  movdqu [rdx], xmm6\n"
    "  movdqu xmm6, [rsp+0x20]\n"
    "  add rsp, 0x38\n"
    "  ret\n"
    "  .balign 32, 0xCC\n"
);

__declspec(noinline) int64_t gf_live_entry_target(int64_t a, int64_t b, float scale, int64_t c, int64_t stack0) {
    volatile int64_t va = a;
    volatile int64_t vb = b;
    volatile int64_t vc = c;
    volatile int64_t vs = stack0;
    if (va == 0x777777) throw 12345;
    if (va == 0xDEAD01) return *reinterpret_cast<volatile int64_t*>(uintptr_t{0x10});
    volatile int64_t acc = va + vb * 2 + vc * 3 + vs * 5;
    return static_cast<int64_t>(static_cast<float>(acc) * scale);
}

std::vector<std::string>* g_callex_log = nullptr;
int64_t (*g_callex_front_orig)(int64_t, int64_t) = nullptr;
int g_callex_front_hits = 0;

__declspec(noinline) int64_t gf_live_callex_target(int64_t x, int64_t y) {
    volatile int64_t vx = x;
    volatile int64_t vy = y;
    if (g_callex_log) g_callex_log->push_back("ORIG");
    volatile int64_t acc = vx * 10 + vy;
    return acc;
}

__declspec(noinline) uint64_t gf_live_bool_raw(uint64_t v) {
    volatile uint64_t vv = v;
    return vv;
}

__declspec(noinline) double gf_live_double_target(float a, double b, int32_t c, bool d, double stack0) {
    volatile float va = a;
    volatile double vb = b;
    volatile int32_t vc = c;
    volatile bool vd = d;
    volatile double vs = stack0;
    return static_cast<double>(va) + vb + static_cast<double>(vc) + (vd ? 10.0 : 0.0) + vs;
}

int64_t gf_callex_front_detour(int64_t x, int64_t y) {
    ++g_callex_front_hits;
    if (g_callex_log) g_callex_log->push_back("FRONT");
    return g_callex_front_orig(x, y);
}

// 6e post-merge: a raw link behind the gameFunctions link, recording the caller kiln.hooks reports for the target.
int64_t (*g_callex_back_orig)(int64_t, int64_t) = nullptr;
KilnHandle g_callex_back_link = 0;
uintptr_t g_callex_back_caller = 0;
int g_callex_back_hits = 0;
int64_t gf_callex_back_detour(int64_t x, int64_t y) {
    ++g_callex_back_hits;
    g_callex_back_caller = kiln::hooks::chain::caller_of(g_callex_back_link);
    return g_callex_back_orig(x, y);
}
// 1A (dev32/gf-perf-fix-1a, S4) adds GameFunctionsEnv::continuation_has_links: with it prepare_call sends a BYPASS_ALL /
// empty-DOWNSTREAM caller with links behind the entry continuation to the slow path (call_ex sets caller 0 around them).
template <typename E>
constexpr bool kEnvHasContinuationLinks = requires(E e) { e.continuation_has_links; };

void test_game_functions_live() {
    using namespace kiln::gate;
    using namespace kiln::gate::functions_schema;

    static const TapDesc kLiveTaps[] = {
        {"midEdit", "gf/TapSite", "", KILN_GF_TAP_MODIFY, false,
         KILN_GF_REG_RAX | KILN_GF_REG_R10, KILN_GF_REG_RAX},
    };
    static const FuncDesc kLiveFuncs[] = {
        {"live.entryTarget", "Live Entry Target", "gf/EntryTarget", "", 0x00880001u,
         KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY, KILN_GF_STABILITY_ADVANCED,
         KILN_GF_MODE_CALL | KILN_GF_MODE_OBSERVE | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER |
             KILN_GF_MODE_CANCEL | KILN_GF_MODE_OVERRIDE,
         5u, 1u, KILN_SIG_S64, 8u, false, nullptr, 0u},
        {"live.tapTarget", "Live Tap Target", "gf/TapTarget", "", 0x00880002u,
         KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY, KILN_GF_STABILITY_SERVICE,
         0u, 1u, 0u, KILN_SIG_S64, 8u, false, kLiveTaps, 1u},
        {"live.callExTarget", "Live CallEx Target", "gf/CallExTarget", "", 0x00880003u,
         KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY, KILN_GF_STABILITY_SERVICE,
         KILN_GF_MODE_CALL | KILN_GF_MODE_OBSERVE | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER |
             KILN_GF_MODE_CANCEL | KILN_GF_MODE_OVERRIDE,
         2u, 0u, KILN_SIG_S64, 8u, false, nullptr, 0u},
    };

    const KilnOwner gf_owner = kiln::reg::owner_create("kiln.gate.functions");
    const KilnOwner adv_mod = kiln::reg::owner_create("mod:liveAdv");
    struct LiveEnvCtx {
        KilnOwner hook_owner;
        KilnOwner adv_owner;
        uintptr_t entry_addr;
        uintptr_t tap_fn_addr;
        uintptr_t tap_site_addr;
        uintptr_t callex_addr;
        int fault_log_calls = 0;
        uintptr_t fault_log_target = 0;
        unsigned long fault_log_code = 0;
    } lctx{
        gf_owner,
        adv_mod,
        reinterpret_cast<uintptr_t>(&gf_live_entry_target),
        reinterpret_cast<uintptr_t>(&gf_asm_tap_target),
        reinterpret_cast<uintptr_t>(&gf_asm_tap_site[0]),
        reinterpret_cast<uintptr_t>(&gf_live_callex_target),
    };

    GameFunctionsEnv env{};
    env.side = KILN_SIDE_SERVER;
    env.image_base = kiln::image().base;
    env.image_size = kiln::image().size;
    env.ctx = &lctx;
    env.resolve_symbol = [](void* c, std::string_view name, uintptr_t* out) -> bool {
        auto* l = static_cast<LiveEnvCtx*>(c);
        if (name == "gf/EntryTarget") { *out = l->entry_addr; return true; }
        if (name == "gf/TapTarget") { *out = l->tap_fn_addr; return true; }
        if (name == "gf/TapSite") { *out = l->tap_site_addr; return true; }
        if (name == "gf/CallExTarget") { *out = l->callex_addr; return true; }
        return false;
    };
    env.owner_name = [](void*, KilnOwner o) { return kiln::reg::owner_name(o); };
    env.owner_alive = [](void*, KilnOwner o) { return o == 0 || kiln::reg::owner_alive(o); };
    env.owner_is_advanced_mod = [](void* c, KilnOwner o) {
        return o == static_cast<LiveEnvCtx*>(c)->adv_owner;
    };
    env.install_entry_hook = [](void* c, uint32_t func_idx, uintptr_t target, uint32_t nstack, uint32_t sret_size, bool,
                                KilnTypedFn tramp, void* user, KilnHandle* out) -> KilnResult {
        auto* l = static_cast<LiveEnvCtx*>(c);
        kiln::hooks::chain::Order order;
        order.label = func_idx == 2 ? "live.callExTarget" : "live.entryTarget";
        return kiln::hooks::chain::install_typed(l->hook_owner, target, order, nstack, tramp, user, out, sret_size,
                                                 nullptr, /*multiplexed=*/true);
    };
    env.install_tap_hook = [](void* c, uint32_t, uint32_t, uintptr_t target, bool, KilnMidFn tramp, void* user,
                              KilnHandle* out) -> KilnResult {
        auto* l = static_cast<LiveEnvCtx*>(c);
        kiln::hooks::chain::Order order;
        order.label = "live.tapTarget#midEdit";
        // kLiveTaps[0] only touches RAX and R10 (no xmm6..xmm15) -> exercises live kiln_hk_mid_gpr!
        return kiln::hooks::chain::install_mid(l->hook_owner, target, order, tramp, user, out, nullptr,
                                               /*multiplexed=*/true, /*gpr_only=*/true);
    };
    env.call_original_frame = [](void*, KilnCallFrame* f) -> KilnResult {
        return kiln::hooks::chain::call_original_frame(f);
    };
    env.caller_of = [](void*, KilnHandle link) -> uintptr_t { return kiln::hooks::chain::caller_of(link); };
    env.link_slot = [](void*, KilnHandle link) -> uint32_t { return kiln::hooks::chain::target_slot_of(link); };
    env.caller_at_slot = [](void*, uint32_t slot) -> uintptr_t { return kiln::hooks::chain::caller_at_slot(slot); };
    env.entry_continuation = [](void*, KilnHandle link) -> uintptr_t {
        return kiln::hooks::chain::continuation_of(link);
    };
    env.exchange_caller = [](void*, KilnHandle link, uintptr_t caller) -> uintptr_t {
        return kiln::hooks::chain::exchange_caller(link, caller);
    };
    env.continuation_has_links = [](void*, KilnHandle link) -> bool {
        return kiln::hooks::chain::continuation_has_links(link);
    };
    env.call_with_frame = [](void*, uintptr_t target, KilnCallFrame* f, uint32_t nstack) -> bool {
        return kiln::hooks::seh::call_gf_frame(reinterpret_cast<void*>(target), f, nstack);
    };
    env.log_call_fault = [](void* c, uintptr_t target, unsigned long code) {
        auto* l = static_cast<LiveEnvCtx*>(c);
        ++l->fault_log_calls;
        l->fault_log_target = target;
        l->fault_log_code = code;
    };
    env.guarded_invoke_sub = [](void*, KilnGameFuncFn fn, KilnGameFuncCall* call, void* user,
                                volatile const bool* in_orig) -> bool {
        return kiln::hooks::seh::call_gf_sub(fn, call, user, in_orig);
    };
    env.guarded_invoke_tap = [](void*, KilnGameTapFn fn, KilnRegisters* regs, uintptr_t caller, void* user) -> bool {
        return kiln::hooks::seh::call_gf_tap(fn, regs, caller, user);
    };

    GameFunctionsCore core(env, kLiveFuncs, 3);
    const KilnGateFunctionsApi* api = core.table();
    const KilnOwner mod_a = kiln::reg::owner_create("mod:liveA");
    const KilnOwner mod_b = kiln::reg::owner_create("mod:liveB");

    // 1. Direct call() before hooking: 5 args including xmm2 float and stack0, plus SEH fault check!
    {
        KilnCallFrame f{};
        uint64_t stack_buf[1] = {4};
        f.gpr[0] = 10;
        f.gpr[1] = 2;
        const float sc = 2.0f;
        std::memcpy(f.xmm[2], &sc, sizeof(sc));
        f.gpr[3] = 3;
        f.stack = stack_buf;
        // acc = 10 + 4 + 9 + 20 = 43, * 2.0f = 86
        check(api->call(mod_a, 0x00880001u, &f) == KILN_OK && static_cast<int64_t>(f.rax) == 86,
              "gf-live: direct call() through kiln_hk_call_frame (mixed GPR+XMM+stack0)");

        f.gpr[0] = 0xDEAD01;
        check(api->call(mod_a, 0x00880001u, &f) == KILN_GF_ERR_FAULTED,
              "gf-live: direct call() catches real Win64 AV via SEH -> KILN_GF_ERR_FAULTED");
    }

    // 2. Single-hook multiplexing on live x64 function (before + after + observe -> 1 physical hook)
    struct ObsSeen {
        int64_t rax = 0;
        uintptr_t caller = 0;
        int runs = 0;
    } obs;
    KilnGameFuncSubDesc d{};
    d.size = sizeof(d);
    d.func_id = 0x00880001u;
    d.phase = KILN_GF_PHASE_BEFORE;
    KilnHandle h_before = 0, h_after = 0, h_obs = 0;
    check(api->subscribe(mod_a, &d, [](KilnGameFuncCall* c, void*) {
        c->frame->gpr[0] += 1;     // 10 -> 11
        c->frame->stack[0] += 1;   // 4 -> 5
    }, nullptr, &h_before) == KILN_OK, "gf-live: subscribe before");
    d.phase = KILN_GF_PHASE_AFTER;
    check(api->subscribe(mod_a, &d, [](KilnGameFuncCall* c, void*) {
        c->frame->rax += 100;
    }, nullptr, &h_after) == KILN_OK, "gf-live: subscribe after");
    d.phase = KILN_GF_PHASE_OBSERVE;
    check(api->subscribe(mod_b, &d, [](KilnGameFuncCall* c, void* u) {
        auto* o = static_cast<ObsSeen*>(u);
        o->rax = static_cast<int64_t>(c->frame->rax);
        o->caller = c->caller;
        ++o->runs;
        c->frame->rax = 0xBADBAD;  // read-only snapshot; must not leak!
    }, &obs, &h_obs) == KILN_OK, "gf-live: subscribe observe");

    check(kiln::hooks::chain::chain_of(lctx.entry_addr).size() == 1,
          "gf-live: 3 subscribers installed exactly 1 physical kiln_hk_typed link");

    // Call real x64 function directly: acc = 11 + 4 + 9 + 25 = 49, * 2.0f = 98, + 100 = 198
    const int64_t r1 = gf_live_entry_target(10, 2, 2.0f, 3, 4);
    check(r1 == 198 && obs.runs == 1 && obs.rax == 198 && obs.caller != 0,
          "gf-live: live before+orig+after+observe chain returned 198 with non-zero caller and isolated observe");

    // 3. Override + call_original + C++ exception propagation through call_original + SEH fault in override
    d.phase = KILN_GF_PHASE_OVERRIDE;
    KilnHandle h_ov = 0;
    check(api->subscribe(mod_a, &d, [](KilnGameFuncCall* c, void* u) {
        auto* a = static_cast<const KilnGateFunctionsApi*>(u);
        a->call_original(c);
        c->frame->rax += 1000;
    }, const_cast<KilnGateFunctionsApi*>(api), &h_ov) == KILN_OK, "gf-live: subscribe override");

    const int64_t r2 = gf_live_entry_target(10, 2, 2.0f, 3, 4);
    check(r2 == 1198, "gf-live: live override + call_original + after returned 1198");

    // Original throws C++ int(12345) while called through override::call_original:
    // call_gf_sub MUST let it unwind (in_original == true) and MUST NOT disable h_ov!
    int caught = 0;
    try {
        (void)gf_live_entry_target(0x777777 - 1, 0, 1.0f, 0, 0);
    } catch (int e) {
        caught = e;
    }
    KilnGameFuncInfo fi{};
    fi.size = sizeof(fi);
    check(caught == 12345 && api->info(0x00880001u, &fi) == KILN_OK && fi.override_count == 1,
          "gf-live: C++ exception from original unwound through override::call_original without blaming override");

    // Faulting higher-seq override: real Win64 AV caught by call_gf_sub SEH, disabled, fallback runs original!
    KilnHandle h_bad_ov = 0;
    check(api->subscribe(mod_b, &d, [](KilnGameFuncCall*, void*) {
        volatile int* p = reinterpret_cast<volatile int*>(uintptr_t{0x10});
        *p = 1;
    }, nullptr, &h_bad_ov) == KILN_OK, "gf-live: subscribe faulting override");
    const int64_t r3 = gf_live_entry_target(10, 2, 2.0f, 3, 4);
    check(r3 == 198 && api->info(0x00880001u, &fi) == KILN_OK && fi.override_count == 1,
          "gf-live: faulting override caught by Win64 SEH, disabled, fell back to original (198)");

    // 4. Live mid-function tap via safetyhook MidHook + write_mask enforcement!
    check(gf_asm_tap_target(5) == 271, "gf-live: unhooked tap target returns 5 + 10 + 0x100 = 271");
    KilnGameFuncTapDesc td{};
    td.size = sizeof(td);
    td.func_id = 0x00880002u;
    td.tap_index = 0;
    td.mode = KILN_GF_TAP_MODIFY;
    KilnHandle h_tap = 0;
    check(api->subscribe_tap(mod_a, &td, [](KilnRegisters* r, uintptr_t, void*) {
        r->rax = 1000;     // IN write_mask -> committed
        r->r10 = 0x9999;   // NOT in write_mask -> discarded!
    }, nullptr, &h_tap) == KILN_OK, "gf-live: subscribe_tap on live x64 mid-site");
    check(gf_asm_tap_target(5) == 1266,
          "gf-live: live MidHook tap committed rax=1000 and discarded r10 (1000 + 10 + 0x100 = 1266)");

    // 5. Live call_ex(BYPASS_ALL) and call_ex(DOWNSTREAM) with a real front raw detour installed ahead of game_functions
    {
        const KilnOwner front_owner = kiln::reg::owner_create("mod:frontRaw");
        KilnHookOrder front_order{};
        front_order.size = sizeof(front_order);
        front_order.priority = 100;  // runs strictly ahead of game_functions (priority 0)
        front_order.label = KilnStr{"front/raw", 9};
        KilnHandle h_front = 0;
        check(H->raw_detour(front_owner, lctx.callex_addr, &front_order, reinterpret_cast<void*>(&gf_callex_front_detour),
                            reinterpret_cast<void**>(&g_callex_front_orig), &h_front) == KILN_OK && h_front != 0,
              "gf-live: installed front raw detour ahead of game_functions");

        std::vector<std::string> cex_log;
        g_callex_log = &cex_log;
        g_callex_front_hits = 0;

        bool cancel_b0 = true;
        struct SubInfo {
            std::vector<std::string>* log;
            const char* tag;
            int64_t delta_x;
            int64_t delta_rax;
            bool* cancel_flag;
        };
        SubInfo sb0{&cex_log, "B0", 0, 0, &cancel_b0};
        SubInfo sbm10{&cex_log, "B-10", 1, 0, nullptr};
        SubInfo sbm100{&cex_log, "B-100", 2, 0, nullptr};
        SubInfo sam10{&cex_log, "A-10", 0, 10, nullptr};
        SubInfo sa0{&cex_log, "A0", 0, 1000, nullptr};

        auto cex_before = [](KilnGameFuncCall* c, void* u) {
            auto* s = static_cast<SubInfo*>(u);
            s->log->push_back(s->tag);
            c->frame->gpr[0] += static_cast<uint64_t>(s->delta_x);
            if (s->cancel_flag && *s->cancel_flag) {
                c->flags |= KILN_GF_CALL_CANCELLED;
                c->frame->rax = 999;
            }
        };
        auto cex_after = [](KilnGameFuncCall* c, void* u) {
            auto* s = static_cast<SubInfo*>(u);
            s->log->push_back(s->tag);
            c->frame->rax += static_cast<uint64_t>(s->delta_rax);
        };

        auto sub_cex = [&](uint32_t phase, int32_t prio, KilnGameFuncFn fn, SubInfo* info) {
            KilnGameFuncSubDesc sd{};
            sd.size = sizeof(sd);
            sd.func_id = 0x00880003u;
            sd.phase = phase;
            sd.priority = prio;
            KilnHandle h = 0;
            check(api->subscribe(mod_a, &sd, fn, info, &h) == KILN_OK && h != 0,
                  std::string("gf-live: call_ex sub ").append(info->tag).c_str());
        };
        sub_cex(KILN_GF_PHASE_BEFORE, 0, cex_before, &sb0);
        sub_cex(KILN_GF_PHASE_BEFORE, -10, cex_before, &sbm10);
        sub_cex(KILN_GF_PHASE_BEFORE, -100, cex_before, &sbm100);
        sub_cex(KILN_GF_PHASE_AFTER, -10, cex_after, &sam10);
        sub_cex(KILN_GF_PHASE_AFTER, 0, cex_after, &sa0);

        // Initial game call: front raw detour sees it ONCE, B0 cancels before B-10/B-100/ORIG run.
        const int64_t r_init = gf_live_callex_target(10, 5);
        const std::vector<std::string> want_init = {"FRONT", "B0", "A-10", "A0"};
        check(g_callex_front_hits == 1 && r_init == 999 + 10 + 1000 && cex_log == want_init,
              "gf-live: initial call hit front raw detour ONCE and B0 cancelled");

        // Downstream redelivery (below_priority=0): front raw detour is NOT re-entered (still 1 hit!),
        // B0/A0 skipped, B-10 (+1) -> B-100 (+2) -> ORIG(13, 5) = 135 -> A-10 (+10) = 145!
        cex_log.clear();
        KilnCallFrame df{};
        df.gpr[0] = 10;
        df.gpr[1] = 5;
        check(api->call_ex(mod_a, 0x00880003u, &df, 0, KILN_GF_CALL_EX_DOWNSTREAM) == KILN_OK,
              "gf-live: call_ex(DOWNSTREAM) returned OK");
        const std::vector<std::string> want_down = {"B-10", "B-100", "ORIG", "A-10"};
        check(g_callex_front_hits == 1 && static_cast<int64_t>(df.rax) == 145 && cex_log == want_down,
              "gf-live: call_ex(DOWNSTREAM) bypassed front raw detour (still 1 hit), ran only priority<0 + continuation (145)");

        // Unhooked BYPASS_ALL: front raw detour NOT entered (still 1 hit!), ALL gameFunctions subscribers skipped!
        cex_log.clear();
        KilnCallFrame bf{};
        bf.gpr[0] = 10;
        bf.gpr[1] = 5;
        check(api->call_ex(mod_a, 0x00880003u, &bf, 0, KILN_GF_CALL_EX_BYPASS_ALL) == KILN_OK,
              "gf-live: call_ex(BYPASS_ALL) returned OK");
        const std::vector<std::string> want_bypass = {"ORIG"};
        check(g_callex_front_hits == 1 && static_cast<int64_t>(bf.rax) == 105 && cex_log == want_bypass,
              "gf-live: call_ex(BYPASS_ALL) bypassed front raw detour and all subscribers, called continuation directly (105)");

        // Contrast: plain call() DOES enter the hooked entry point (front raw detour hits becomes 2).
        cex_log.clear();
        cancel_b0 = false;
        KilnCallFrame cf{};
        cf.gpr[0] = 10;
        cf.gpr[1] = 5;
        check(api->call(mod_a, 0x00880003u, &cf) == KILN_OK && g_callex_front_hits == 2 &&
                  static_cast<int64_t>(cf.rax) == 135 + 10 + 1000,
              "gf-live: plain call() enters front raw detour (hits==2) + full chain");

        // Recursive live call_ex(DOWNSTREAM, 0) from inside an active OVERRIDE(0) with downstream OVERRIDE(-20)
        // calling call_original(): proves DirectTarget vs LiveHook OrigContext nesting on real x64 stack!
        {
            struct LiveInnerOv {
                const KilnGateFunctionsApi* api;
                std::vector<std::string>* log;
            } inner_ov{api, &cex_log};
            KilnGameFuncSubDesc iod{};
            iod.size = sizeof(iod);
            iod.func_id = 0x00880003u;
            iod.phase = KILN_GF_PHASE_OVERRIDE;
            iod.priority = -20;
            KilnHandle h_inner_ov = 0;
            check(api->subscribe(mod_a, &iod, [](KilnGameFuncCall* c, void* u) {
                auto* io = static_cast<LiveInnerOv*>(u);
                io->log->push_back("OV-20");
                (void)io->api->call_original(c);
                c->frame->rax += 500;
            }, &inner_ov, &h_inner_ov) == KILN_OK, "gf-live: sub inner override -20");

            struct LiveOuterOv {
                const KilnGateFunctionsApi* api;
                KilnOwner owner;
                std::vector<std::string>* log;
                KilnResult inner_rc = KILN_ERR_INTERNAL;
                int64_t inner_rax = 0;
            } outer_ov{api, mod_a, &cex_log};
            KilnGameFuncSubDesc ood{};
            ood.size = sizeof(ood);
            ood.func_id = 0x00880003u;
            ood.phase = KILN_GF_PHASE_OVERRIDE;
            ood.priority = 0;
            KilnHandle h_outer_ov = 0;
            check(api->subscribe(mod_a, &ood, [](KilnGameFuncCall* c, void* u) {
                auto* oo = static_cast<LiveOuterOv*>(u);
                oo->log->push_back("OV0");
                KilnCallFrame inner_f{};
                inner_f.gpr[0] = 2;
                inner_f.gpr[1] = 1;
                oo->inner_rc = oo->api->call_ex(oo->owner, 0x00880003u, &inner_f, 0, KILN_GF_CALL_EX_DOWNSTREAM);
                oo->inner_rax = static_cast<int64_t>(inner_f.rax);
                (void)oo->api->call_original(c);
                c->frame->rax += static_cast<uint64_t>(oo->inner_rax);
            }, &outer_ov, &h_outer_ov) == KILN_OK, "gf-live: sub outer override 0");

            cex_log.clear();
            // Live call: FRONT (hits->3), B0, B-10 (+1), B-100 (+2) -> x=13, y=5
            // -> OV0 runs inner DOWNSTREAM(0): B-10 (+1), B-100 (+2) -> x=5, y=1 -> OV-20 -> ORIG(5,1)=51 -> +500=551 -> A-10 (+10) = 561
            // -> OV0 calls LiveHook call_original: ORIG(13,5)=135 -> +561 = 696
            // -> outer AFTER: A-10 (+10), A0 (+1000) -> 1706
            const int64_t r_nested = gf_live_callex_target(10, 5);
            const std::vector<std::string> want_nested = {
                "FRONT", "B0", "B-10", "B-100", "OV0", "B-10", "B-100", "OV-20", "ORIG", "A-10", "ORIG", "A-10", "A0"};
            check(outer_ov.inner_rc == KILN_OK && outer_ov.inner_rax == 561 && g_callex_front_hits == 3 &&
                      r_nested == 1706 && cex_log == want_nested,
                  "gf-live: recursive call_ex(DOWNSTREAM) inside live OVERRIDE nests DirectTarget and LiveHook cleanly (1706)");

            api->unsubscribe(h_outer_ov);
            api->unsubscribe(h_inner_ov);
        }

        // continuation_of contract: invalid, out-of-bounds, live raw, mid (0), revoked (0), and revived (old 0, new non-0)
        check(kiln::hooks::chain::continuation_of(0) == 0, "gf-live: continuation_of(0) == 0");
        check(kiln::hooks::chain::continuation_of((uint64_t{kiln::hooks::chain::kMaxLinks + 5} << 32) | 1u) == 0,
              "gf-live: continuation_of(out-of-range) == 0");
        check(kiln::hooks::chain::continuation_of(h_front) != 0, "gf-live: continuation_of(live raw) != 0");
        const auto mid_links = kiln::hooks::chain::chain_of(lctx.tap_site_addr);
        check(!mid_links.empty() && kiln::hooks::chain::continuation_of(mid_links[0]) == 0,
              "gf-live: continuation_of(mid link) == 0");

        g_callex_log = nullptr;
        H->revoke(h_front);
        check(kiln::hooks::chain::continuation_of(h_front) == 0, "gf-live: continuation_of(revoked raw) == 0");

        // Re-install (revive) front raw detour -> old handle stays 0, new handle returns non-zero continuation
        KilnHandle h_front2 = 0;
        check(H->raw_detour(front_owner, lctx.callex_addr, &front_order, reinterpret_cast<void*>(&gf_callex_front_detour),
                            reinterpret_cast<void**>(&g_callex_front_orig), &h_front2) == KILN_OK && h_front2 != 0 &&
                  h_front2 != h_front,
              "gf-live: revived front raw detour with new handle");
        check(kiln::hooks::chain::continuation_of(h_front) == 0 &&
                  kiln::hooks::chain::continuation_of(h_front2) != 0,
              "gf-live: continuation_of(stale handle)==0, continuation_of(revived handle)!=0");
        H->revoke(h_front2);
    }

    api->revoke_owner(mod_a);
    api->revoke_owner(mod_b);
    check(gf_asm_tap_target(5) == 271, "gf-live: after revoke_owner, dormant tap forwards original cleanly (271)");

    // 6. Live Wine x64 verification of perf fast paths: BeforeOnly CONTINUE + kiln_hk_call_frame0,
    //    kiln_hk_mid_gpr XMM6 preservation, KILN_GF_SUB_TYPED_ISOLATED, address/prepare_call/note_call_fault,
    //    and multi-thread Win32 Asymmetric EBR (FlushProcessWriteBuffers) hammer!
    {
        // 6a. BeforeOnly fast path (KILN_TYPED_CONTINUE -> typed_dispatch_lite -> kiln_hk_call_frame0) + cancel SKIP
        bool do_cancel = false;
        KilnGameFuncSubDesc bsd{};
        bsd.size = sizeof(bsd);
        bsd.func_id = 0x00880003u;
        bsd.phase = KILN_GF_PHASE_BEFORE;
        bsd.priority = 0;
        KilnHandle h_bo = 0;
        check(api->subscribe(mod_a, &bsd, [](KilnGameFuncCall* c, void* u) {
            if (*static_cast<bool*>(u)) {
                c->flags |= KILN_GF_CALL_CANCELLED;
                c->frame->rax = 777;
                return;
            }
            c->frame->gpr[0] += 2;
        }, &do_cancel, &h_bo) == KILN_OK, "gf-live: BeforeOnly sub on 0-stack-arg target");
        // (10 + 2) * 10 + 5 = 125 through KILN_TYPED_CONTINUE -> kiln_hk_call_frame0
        check(gf_live_callex_target(10, 5) == 125,
              "gf-live: BeforeOnly CONTINUE fast path + kiln_hk_call_frame0 returned 125");
        do_cancel = true;
        check(gf_live_callex_target(10, 5) == 777,
              "gf-live: BeforeOnly cancelled returns KILN_TYPED_SKIP (777)");
        do_cancel = false;

        // 6b. address(), tap_address(), prepare_call(), note_call_fault()
        check(api->address(0x00880003u) == lctx.callex_addr && api->tap_address(0x00880002u, 0) == lctx.tap_site_addr,
              "gf-live: address() and tap_address() return live x64 targets");
        uintptr_t prep_tgt = 0;
        using Fn2 = int64_t (*)(int64_t, int64_t);
        check(api->prepare_call(0, 0x00880003u, 0, 0, &prep_tgt) == KILN_OK && prep_tgt == lctx.callex_addr &&
                  reinterpret_cast<Fn2>(prep_tgt)(3, 4) == 54,
              "gf-live: prepare_call(normal) invokes live hooked target ((3+2)*10+4=54)");
        check(api->prepare_call(0, 0x00880003u, 0, KILN_GF_CALL_EX_BYPASS_ALL, &prep_tgt) == KILN_OK &&
                  prep_tgt != 0 && prep_tgt != lctx.callex_addr && reinterpret_cast<Fn2>(prep_tgt)(3, 4) == 34,
              "gf-live: prepare_call(BYPASS_ALL) returns live continuation bypassing BEFORE (3*10+4=34)");
        check(api->prepare_call(0, 0x00880003u, 10, KILN_GF_CALL_EX_DOWNSTREAM, &prep_tgt) == KILN_GF_ERR_USE_SLOW_CALL,
              "gf-live: prepare_call(DOWNSTREAM) with live downstream sub returns KILN_GF_ERR_USE_SLOW_CALL");
        // A raw detour behind the gameFunctions link (priority below its 0): the continuation now runs that link,
        // which would read this thread's stale caller (call_ex sets 0 around it): prepare_call answers USE_SLOW_CALL.
        {
            const KilnOwner back_owner = kiln::reg::owner_create("mod:backRaw");
            KilnHookOrder back_order{};
            back_order.size = sizeof(back_order);
            back_order.priority = -100;
            back_order.label = KilnStr{"back/raw", 8};
            KilnHandle h_back = 0;
            check(H->raw_detour(back_owner, lctx.callex_addr, &back_order,
                                reinterpret_cast<void*>(&gf_callex_front_detour),
                                reinterpret_cast<void**>(&g_callex_front_orig), &h_back) == KILN_OK && h_back != 0,
                  "gf-live: installed a raw detour behind game_functions");
            check(kiln::hooks::chain::continuation_has_links(h_back) == false,
                  "gf-live: the last link's continuation reaches the original directly");
            check(api->prepare_call(0, 0x00880003u, 0, KILN_GF_CALL_EX_BYPASS_ALL, &prep_tgt) ==
                      KILN_GF_ERR_USE_SLOW_CALL && prep_tgt == 0,
                  "gf-live: prepare_call(BYPASS_ALL) with a link behind the continuation returns USE_SLOW_CALL");
            H->revoke(h_back);
            check(api->prepare_call(0, 0x00880003u, 0, KILN_GF_CALL_EX_BYPASS_ALL, &prep_tgt) == KILN_OK &&
                      prep_tgt != 0 && prep_tgt != lctx.callex_addr,
                  "gf-live: with the link behind revoked, prepare_call(BYPASS_ALL) returns the continuation again");
        }
        api->note_call_fault(0x00880003u, lctx.callex_addr, 0xC0000005ul);
        check(lctx.fault_log_calls == 1 && lctx.fault_log_target == lctx.callex_addr &&
                  lctx.fault_log_code == 0xC0000005ul,
              "gf-live: note_call_fault logs fault code via host env");
        api->unsubscribe(h_bo);

        // 6c. kiln_hk_mid_gpr preserves callee-saved XMM6 + KILN_GF_SUB_TYPED_ISOLATED trusted vs untrusted live tap
        KilnGameFuncTapDesc itd{};
        itd.size = sizeof(itd);
        itd.func_id = 0x00880002u;
        itd.tap_index = 0;
        itd.mode = KILN_GF_TAP_MODIFY;
        itd.flags = KILN_GF_SUB_TYPED_ISOLATED;
        KilnHandle h_iso_t = 0;
        static bool xmm6_read_zero = false;
        check(api->subscribe_tap(mod_a, &itd, [](KilnRegisters* r, uintptr_t, void*) {
            // kiln_hk_mid_gpr does not save xmm6..xmm15: kiln_hk_mid_dispatch zeroes their slots (no stale stack).
            static const KilnXmm zero{};
            xmm6_read_zero = std::memcmp(&r->xmm6, &zero, sizeof(zero)) == 0 &&
                             std::memcmp(&r->xmm15, &zero, sizeof(zero)) == 0;
            r->rax += 100;
            // Even if handler scribbles regs->xmm6 on stack, kiln_hk_mid_gpr never restores xmm6..xmm15!
            std::memset(&r->xmm6, 0xAB, sizeof(r->xmm6));
        }, nullptr, &h_iso_t) == KILN_OK, "gf-live: subscribe trusted TYPED_ISOLATED tap on gpr_only mid-hook");
        KilnGameFuncTapDesc itd_adv = itd;
        itd_adv.flags = KILN_GF_SUB_TYPED_ISOLATED | KILN_GF_SUB_ADVANCED_MOD;
        KilnHandle h_iso_adv = 0;
        // live.tapTarget is SERVICE stability so adv_mod is denied; test direct call with trusted tap + xmm6 check!
        check(api->subscribe_tap(adv_mod, &itd_adv, [](KilnRegisters*, uintptr_t, void*) {}, nullptr, &h_iso_adv) ==
                  KILN_GF_ERR_STABILITY_DENIED,
              "gf-live: advanced mod denied on SERVICE tap even with TYPED_ISOLATED");
        uint64_t xmm6_out[2] = {0, 0};
        const int64_t r_xmm = gf_asm_tap_check_xmm6(5, xmm6_out);
        check(r_xmm == 371 && xmm6_out[0] == 0x1122334455667788ull && xmm6_out[1] == 0x99AABBCCDDEEFF00ull,
              "gf-live: kiln_hk_mid_gpr preserved hardware XMM6 sentinel across TYPED_ISOLATED tap (5+100+10+256=371)");
        check(xmm6_read_zero, "gf-live: a gpr_only tap reads xmm6..xmm15 as zero, not the stub frame's stale stack");
        api->unsubscribe(h_iso_t);

        // 6c'. The EBR mode: never the asymmetric barrier under Wine/Proton (NtFlushProcessWriteBuffers is a stub).
        const bool under_wine =
            GetProcAddress(GetModuleHandleW(L"ntdll.dll"), "wine_get_version") != nullptr;
        check(GameFunctionsCore::ebr_asymmetric() == !under_wine,
              under_wine ? "gf-live: Wine/Proton: EBR uses the seq_cst path, not FlushProcessWriteBuffers"
                         : "gf-live: Windows: EBR uses the asymmetric FlushProcessWriteBuffers barrier");

        // 6d. Live Wine multi-thread Asymmetric EBR (FlushProcessWriteBuffers) hammer!
        constexpr uint64_t kLiveMagic = 0xCAFEBABE12345678ull;
        struct LiveBox {
            std::atomic<uint64_t> magic{kLiveMagic};
            std::atomic<int>* destroyed = nullptr;
            std::atomic<int>* bad = nullptr;
        };
        std::atomic<int> allocs{0}, destroys{0}, bad_reads{0};
        std::atomic<bool> stop_ebr{false};
        auto destroy_live = [](void* u) {
            auto* b = static_cast<LiveBox*>(u);
            b->magic.store(0, std::memory_order_relaxed);
            b->destroyed->fetch_add(1, std::memory_order_relaxed);
            delete b;
        };
        auto live_before = [](KilnGameFuncCall* c, void* u) {
            auto* b = static_cast<LiveBox*>(u);
            if (b->magic.load(std::memory_order_relaxed) != kLiveMagic) {
                b->bad->fetch_add(1, std::memory_order_relaxed);
            }
            c->frame->gpr[0] += 1;
        };
        std::vector<std::thread> readers;
        for (int t = 0; t < 4; ++t) {
            readers.emplace_back([&, t]() {
                int64_t acc = 0;
                for (int i = 0; !stop_ebr.load(std::memory_order_relaxed) || i < 500; ++i) {
                    acc += gf_live_callex_target(t + 1, i & 7);
                }
                (void)acc;
            });
        }
        for (int iter = 0; iter < 150; ++iter) {
            auto* b = new LiveBox{};
            b->destroyed = &destroys;
            b->bad = &bad_reads;
            allocs.fetch_add(1, std::memory_order_relaxed);
            KilnGameFuncSubDesc hs{};
            hs.size = sizeof(hs);
            hs.func_id = 0x00880003u;
            hs.phase = (iter & 1) ? KILN_GF_PHASE_BEFORE : KILN_GF_PHASE_AFTER;
            hs.destroy_user = destroy_live;
            KilnHandle h = 0;
            if (api->subscribe(mod_a, &hs, live_before, b, &h) == KILN_OK) {
                api->unsubscribe(h);
            } else {
                delete b;
            }
        }
        stop_ebr.store(true, std::memory_order_relaxed);
        for (auto& th : readers) th.join();
        KilnHandle h_drain = 0;
        if (api->subscribe(mod_a, &bsd, [](KilnGameFuncCall*, void*) {}, nullptr, &h_drain) == KILN_OK) {
            api->unsubscribe(h_drain);
        }
        check(bad_reads.load() == 0 && destroys.load() == allocs.load() && allocs.load() == 150,
              "gf-live: multi-thread EBR hammer (asymmetric on Windows, seq_cst under Wine) reclaimed all 150 subs");

        // 6e. Generated game_functions/common.g.h Win64 direct prepare_call + leaf SEH + note_call_fault + fallback
        {
            namespace gf = kiln::gate::functions;
            const std::string raii_sentinel = "win64-direct-seh-raii";

            // Direct Win64 call with 5 args (GPR + XMM2 float + stack0) via detail::call_impl<..., DirectWin64=true>
            const auto r_ok = gf::detail::call_impl<int64_t, 1, true>(
                api, mod_a, 0x00880001u, std::index_sequence<0, 1, 2, 3, 4>{},
                int64_t{10}, int64_t{2}, 2.0f, int64_t{3}, int64_t{4});
            check(r_ok.ok() && r_ok.value == 86,
                  "gf-live: generated direct Win64 call_impl(5 args incl xmm2+stack0) returned 86");

            // Real hardware AV (0xC0000005) caught by leaf direct_call_seh inside a frame with non-trivial C++ RAII
            const int prev_fault_logs = lctx.fault_log_calls;
            lctx.fault_log_target = 0;
            lctx.fault_log_code = 0;
            const auto r_av = gf::detail::call_impl<int64_t, 1, true>(
                api, mod_a, 0x00880001u, std::index_sequence<0, 1, 2, 3, 4>{},
                int64_t{0xDEAD01}, int64_t{0}, 1.0f, int64_t{0}, int64_t{0});
            check(r_av.status == KILN_GF_ERR_FAULTED && lctx.fault_log_calls == prev_fault_logs + 1 &&
                      lctx.fault_log_target == lctx.entry_addr && lctx.fault_log_code == 0xC0000005ul &&
                      raii_sentinel == "win64-direct-seh-raii",
                  "gf-live: generated direct Win64 call catches real AV (0xC0000005) in leaf SEH and calls note_call_fault");

            // Active fake -> prepare_call returns KILN_GF_ERR_USE_SLOW_CALL -> call_impl falls back cleanly to api->call
            KilnHandle h_fk = 0;
            check(api->set_fake(0x00880001u, [](KilnCallFrame* f, void*) -> KilnResult {
                f->rax = 4242;
                return KILN_OK;
            }, nullptr, &h_fk) == KILN_OK, "gf-live: set_fake for direct-call USE_SLOW_CALL test");
            const auto r_fk = gf::detail::call_impl<int64_t, 1, true>(
                api, mod_a, 0x00880001u, std::index_sequence<0, 1, 2, 3, 4>{},
                int64_t{1}, int64_t{1}, 1.0f, int64_t{1}, int64_t{1});
            check(r_fk.ok() && r_fk.value == 4242,
                  "gf-live: generated direct Win64 call falls back to slow path on KILN_GF_ERR_USE_SLOW_CALL (fake)");
            api->clear_fake(h_fk);

            // call_ex_impl BYPASS_ALL (direct continuation) + DOWNSTREAM (live sub -> slow path, empty -> direct cont)
            KilnHandle h_dir_bo = 0;
            check(api->subscribe(mod_a, &bsd, [](KilnGameFuncCall* c, void*) { c->frame->gpr[0] += 2; }, nullptr,
                                 &h_dir_bo) == KILN_OK,
                  "gf-live: sub BEFORE(0) for direct call_ex_impl test");
            const auto r_by = gf::detail::call_ex_impl<int64_t, 0, true>(
                api, mod_a, 0x00880003u, 0, KILN_GF_CALL_EX_BYPASS_ALL, std::index_sequence<0, 1>{},
                int64_t{3}, int64_t{4});
            const auto r_dn_live = gf::detail::call_ex_impl<int64_t, 0, true>(
                api, mod_a, 0x00880003u, 10, KILN_GF_CALL_EX_DOWNSTREAM, std::index_sequence<0, 1>{},
                int64_t{3}, int64_t{4});
            const auto r_dn_empty = gf::detail::call_ex_impl<int64_t, 0, true>(
                api, mod_a, 0x00880003u, -10, KILN_GF_CALL_EX_DOWNSTREAM, std::index_sequence<0, 1>{},
                int64_t{3}, int64_t{4});
            check(r_by.ok() && r_by.value == 34 && r_dn_live.ok() && r_dn_live.value == 54 && r_dn_empty.ok() &&
                      r_dn_empty.value == 34,
                  "gf-live: generated direct call_ex_impl handles BYPASS_ALL (34), live DOWNSTREAM (54), empty DOWNSTREAM (34)");
            api->unsubscribe(h_dir_bo);

            // Non-OK error from prepare_call returns immediately without calling api->call
            KilnGateFunctionsApi err_api = *api;
            static int unexpected_slow_calls = 0;
            unexpected_slow_calls = 0;
            err_api.call = [](KilnOwner, uint32_t, KilnCallFrame*) -> KilnResult {
                ++unexpected_slow_calls;
                return KILN_OK;
            };
            const auto r_nf = gf::detail::call_impl<int64_t, 0, true>(
                &err_api, mod_a, 0xDEADBEEFu, std::index_sequence<0, 1>{}, int64_t{1}, int64_t{2});
            check(r_nf.status == KILN_ERR_NOT_FOUND && unexpected_slow_calls == 0,
                  "gf-live: direct Win64 call returns prepare_call error immediately without invoking api->call");

            // Legacy 176B header.size falls back cleanly to api->call / api->call_ex
            KilnGateFunctionsApi old_api = *api;
            old_api.header.size = offsetof(KilnGateFunctionsApi, tap_state) + sizeof(old_api.tap_state);
            old_api.prepare_call = nullptr;
            old_api.note_call_fault = nullptr;
            const auto r_old = gf::detail::call_impl<int64_t, 0, true>(
                &old_api, mod_a, 0x00880003u, std::index_sequence<0, 1>{}, int64_t{3}, int64_t{4});
            const auto r_old_ex = gf::detail::call_ex_impl<int64_t, 0, true>(
                &old_api, mod_a, 0x00880003u, 0, KILN_GF_CALL_EX_BYPASS_ALL, std::index_sequence<0, 1>{},
                int64_t{3}, int64_t{4});
            check(r_old.ok() && r_old.value == 34 && r_old_ex.ok() && r_old_ex.value == 34,
                  "gf-live: legacy 176B table falls back cleanly from direct Win64 call_impl/call_ex_impl to slow path");

            // Direct Win64 ABI type parity: bool return (al=2 -> true, rax=0x123400 -> false) + float/double/bool/stack0
            KilnGateFunctionsApi type_api = *api;
            type_api.prepare_call = [](KilnOwner, uint32_t sid, int32_t, uint32_t, uintptr_t* out) -> KilnResult {
                if (sid == 1u) { *out = reinterpret_cast<uintptr_t>(&gf_live_bool_raw); return KILN_OK; }
                if (sid == 2u) { *out = reinterpret_cast<uintptr_t>(&gf_live_double_target); return KILN_OK; }
                return KILN_ERR_NOT_FOUND;
            };
            const auto rb_two = gf::detail::call_impl<bool, 0, true>(&type_api, 0, 1u, std::index_sequence<0>{}, uint64_t{2});
            const auto rb_hi = gf::detail::call_impl<bool, 0, true>(&type_api, 0, 1u, std::index_sequence<0>{}, uint64_t{0x123400});
            const auto rd_mix = gf::detail::call_impl<double, 1, true>(
                &type_api, 0, 2u, std::index_sequence<0, 1, 2, 3, 4>{}, 1.5f, 2.25, int32_t{-3}, true, 4.5);
            check(rb_two.ok() && rb_two.value && rb_hi.ok() && !rb_hi.value &&
                      rd_mix.ok() && rd_mix.value > 15.24 && rd_mix.value < 15.26,
                  "gf-live: direct Win64 ABI matches KilnCallFrame for bool (al=2/high-bits), float, double, int32, stack0");

            // Generated call_unhooked (call_ex_impl<..., DirectWin64=true> + BYPASS_ALL) with a second link (a raw
            // detour at -100) behind the gameFunctions link. A direct call of the entry continuation would run that
            // link past the entry stub, so it would read this thread's stale caller. EXPECTS 1A (S4): prepare_call
            // answers USE_SLOW_CALL, the generated code takes api->call_ex, and call_ex sets caller 0 around the
            // continuation (restoring it after). Without 1A only the result and the link's run are checked.
            {
                static const KilnGateFunctionsApi* real_api = nullptr;
                static int slow_calls = 0;
                real_api = api;
                slow_calls = 0;
                KilnGateFunctionsApi spy_api = *api;
                spy_api.call_ex = [](KilnOwner o, uint32_t sid, KilnCallFrame* f, int32_t below,
                                     uint32_t flags) -> KilnResult {
                    ++slow_calls;
                    return real_api->call_ex(o, sid, f, below, flags);
                };
                KilnHandle h_un_bo = 0;
                check(api->subscribe(mod_a, &bsd, [](KilnGameFuncCall* c, void*) { c->frame->gpr[0] += 2; },
                                     nullptr, &h_un_bo) == KILN_OK,
                      "gf-live: sub BEFORE(0) for generated call_unhooked with a link behind");
                const KilnOwner back_owner = kiln::reg::owner_create("mod:backCaller");
                KilnHookOrder back_order{};
                back_order.size = sizeof(back_order);
                back_order.priority = -100;  // behind game_functions (priority 0)
                back_order.label = KilnStr{"back/caller", 11};
                g_callex_back_link = 0;
                check(H->raw_detour(back_owner, lctx.callex_addr, &back_order,
                                    reinterpret_cast<void*>(&gf_callex_back_detour),
                                    reinterpret_cast<void**>(&g_callex_back_orig), &g_callex_back_link) == KILN_OK &&
                          g_callex_back_link != 0,
                      "gf-live: installed a raw detour behind game_functions");
                // A game call through the entry stub: BEFORE +2, then the link behind, which sees a real caller.
                g_callex_back_hits = 0;
                g_callex_back_caller = 0;
                const int64_t via_game = gf_live_callex_target(3, 4);
                const uintptr_t game_caller = g_callex_back_caller;
                check(via_game == 54 && g_callex_back_hits == 1 && game_caller != 0,
                      "gf-live: a game call runs BEFORE and the link behind, which reads the game call's caller");
                g_callex_back_caller = 0xBAD0BAD0ull;
                const auto r_un = gf::detail::call_ex_impl<int64_t, 0, true>(
                    &spy_api, mod_a, 0x00880003u, 0, KILN_GF_CALL_EX_BYPASS_ALL, std::index_sequence<0, 1>{},
                    int64_t{3}, int64_t{4});
                check(r_un.ok() && r_un.value == 34 && g_callex_back_hits == 2,
                      "gf-live: generated call_unhooked skips BEFORE (3*10+4=34) and still runs the link behind");
                if constexpr (kEnvHasContinuationLinks<kiln::gate::GameFunctionsEnv>) {
                    check(slow_calls == 1 && g_callex_back_caller == 0 &&
                              kiln::hooks::chain::caller_of(g_callex_back_link) == game_caller,
                          "gf-live: generated call_unhooked with a link behind takes the slow path (USE_SLOW_CALL), "
                          "the link reads caller 0, and the caller is restored after");
                } else {
                    std::printf("NOTE gf-live: call_unhooked caller-0 check needs 1A S4 (continuation_has_links); "
                                "this head: slow_calls=%d, link caller=%#llx\n",
                                slow_calls, static_cast<unsigned long long>(g_callex_back_caller));
                }
                H->revoke(g_callex_back_link);
                const int slow_before = slow_calls;
                const auto r_un2 = gf::detail::call_ex_impl<int64_t, 0, true>(
                    &spy_api, mod_a, 0x00880003u, 0, KILN_GF_CALL_EX_BYPASS_ALL, std::index_sequence<0, 1>{},
                    int64_t{3}, int64_t{4});
                check(r_un2.ok() && r_un2.value == 34 && slow_calls == slow_before && g_callex_back_hits == 2,
                      "gf-live: with the link behind revoked, generated call_unhooked calls the continuation directly");
                api->unsubscribe(h_un_bo);
                g_callex_back_link = 0;
            }
        }
    }
}

}  // namespace

int main() {
    g_world_thread = GetCurrentThreadId();
    wchar_t tmp[MAX_PATH];
    GetTempPathW(MAX_PATH, tmp);
    g_state_dir = std::filesystem::path(tmp) / L"kiln-hooks-gate-test";
    setup_image();
    g_counter = reinterpret_cast<uintptr_t>(VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
    const Mod mod = load_mod(L"gate-native-mod.dll"), own = load_mod(L"kiln-gate-own.dll"), plug = load_mod(L"kiln-gate-plugin.dll");
    check(mod.h && own.h && plug.h && mod.write && own.write && plug.write, "the test DLLs load");
    if (!mod.h || !own.h || !plug.h) return 1;
    kiln::hooks::native_own_module(reinterpret_cast<uintptr_t>(own.h));  // as api.cpp's load_one for a kiln/services DLL
    auto* hooks = service("kiln.hooks");
    auto* gate = service("kiln.gate");
    check(hooks && gate, "kiln.hooks and kiln.gate are registered services");
    H = static_cast<const KilnHooksApi*>(hooks->table);
    check(H->header.size == sizeof(KilnHooksApi) && offsetof(KilnHooksApi, write_owned) == 328 &&
              offsetof(KilnHooksApi, read_owned) == 336 && offsetof(KilnHooksApi, note_owned) == 344 && offsetof(KilnHooksApi, redirect_call) == 352 && sizeof(KilnHooksApi) == 360,
          "kiln.hooks gains write_owned (328), read_owned (336), note_owned (344) and redirect_call (352): 360 bytes");
    check(hooks->init(), "kiln.hooks starts before kiln.gate");
    test_without_gate(mod);
    check(gate->init(), "kiln.gate starts");
    hook_over_kiln(mod);
    kiln::hooks::boot_complete();  // boot end: kiln.gate runs, the Native tier registers its back-end
    check(log_has("the Native tier answers through kiln.gate's raw tier"), "at boot end the back-end is registered with kiln.gate");
    const std::string order = R"([{"mod":"old","gate":0},{"mod":"new","gate":1}])";
    check(kiln::gate::table_internal()->set_mod_order(KilnStr{order.data(), order.size()}) == KILN_OK, "the load order: old (0), new (1)");
    kiln::gate::world_started(KILN_WORLD_SERVER, 1);
    test_classification(mod, own);
    test_old_members(mod, own, plug);
    test_owned(mod);
    test_read_changes();
    test_read_regions();
    test_read_cost_large();
    test_read_destination();
    test_noted();
    test_patches(mod);
    test_views_report(mod);
    test_outside_hookers();
    test_cost(mod, own, plug, false);
    test_module_unload();
    test_cost(mod, own, plug, true);  // a tombstone live now (review-mu)
    test_game_functions_live();
    test_image_over_private();  // last: module_at keeps the unmapped image in its table (no loader notification tells)
    std::printf("hooks_gate_test: %d passed, %d failed\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
