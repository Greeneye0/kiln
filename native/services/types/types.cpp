// SPDX-License-Identifier: MIT
// gate: binder ecs (kiln.types: ecs[world].systemEnabled/postEvent, actions of the Gate; the type catalog is Kiln's translation)
// gate: raw-function dynamic reflected ECS system update hooks discovered from .rdata at runtime
// kiln.types: the game's type registry, ECS systems and ECS event streams (native/core/abi/services/kiln_types.h).
//  - Types: scan.h finds the static type table in the loaded image (no code pattern). Lookups by hash and name are
//    built once at boot.
//  - Systems: scan.h lists the system descriptors; subscriptions on types.programRunner skip
//    switched-off systems and time every slice while the profiler runs.
//  - Events: the world's streams and the schema's event map, at offsets captured by sigdb (@types/EventStreams).
//    Reads walk the stream pages, posts append to the world's first poster, as the game's own code does. The event
//    hash is checked against the world's map first: an unknown hash crashes the game's distributor.
// Technique credit: Shrouded Engine Tweaks (MIT, Cacaida); docs/re/shrouded-engine-tweaks.md.
#include <windows.h>

#include <atomic>
#include <array>
#include <utility>
#include <chrono>
#include <cstdarg>
#include <cstdio>
#include <list>
#include <memory>
#include <mutex>
#include <string>
#include <unordered_map>

#include "kiln_api.h"
#include "kiln_hook.hpp"
#include "game_functions/types.g.h"
#include "scan.h"
#include "runtime.h"
#include "system_hooks.h"
#include "services/kiln_types.h"
#include "services/kiln_world.h"
#include "services/kiln_caps.h"
#include "ecs_registry.h"
#include "../../core/src/gate_actions.h"
#include "../../core/src/page_access.h"
#include "../../core/src/page_fault.h"
#include "../../plugins/set/src/coexist.h"

namespace {

using namespace ktypes;
namespace gf = kiln::gate::functions;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
Image g_im;
std::vector<uint8_t> g_image_bytes;
std::vector<Range> g_image_readable;
TypeTable g_tt;
std::unordered_map<uint32_t, uint64_t> g_by_hash;
std::unordered_map<std::string_view, uint64_t> g_by_qname;
std::unordered_map<std::string_view, uint64_t> g_by_short;  // unique short names; 0 = ambiguous
std::unordered_map<std::string_view, uint64_t> g_by_short_nods;
std::unordered_map<uint64_t, uint32_t> g_index_of;
std::string g_detail;
// Impact names (since 0.2.0-dev.28): validated once at boot over the immutable image snapshot; read-only afterwards.
ImpactNames g_impact;
constexpr const char* kImpactCap = "types.impact_names";

// Systems
std::vector<System> g_sys;
std::vector<std::pair<uint64_t, uint32_t>> g_sys_by_fn;  // update fn VA -> index
std::unique_ptr<std::atomic<bool>[]> g_off;
std::unique_ptr<std::atomic<uint64_t>[]> g_calls, g_ticks;
std::unique_ptr<std::atomic<uint8_t>[]> g_kinds;
std::atomic<uint32_t> g_off_count{0};
std::atomic<uint64_t> g_prof_state{0};
ProfileWriterGate g_prof_writers;
ProfileCostGuard g_prof_cost;
int64_t g_qpf = 1;
std::mutex g_sys_mu;
ProfileSession g_profile;
// What status().detail says after the guard switched the profiler off, until it is started again (g_sys_mu). Kept for
// the process: a caller reads the string after the lock.
std::list<std::string> g_prof_notes;
const std::string* g_prof_note = nullptr;
SystemOwners g_system_owners;
KilnHandle g_runner_before = 0;
KilnHandle g_runner_after = 0;
std::atomic<bool> g_systems_ok{false};
// When native SET may have appeared since the startup check: after a DLL load or a module-list change (3 s
// fingerprint, no wineserver call), never per tick (the check reaches wineserver once per loaded module under Wine).
kset::ModuleWatch g_modules;
// A module inventory that fails once is retried (coexist.h): the runner goes passive only for a SET runtime that was
// seen (SET's markers; another tool's powrprof.dll is not SET), or after ConflictGate::failures_to_step_aside failed
// inventories in a row. Tick thread only.
kset::ConflictGate g_conflicts;
// The re-checks run on its thread (coexist.h): the server step starts a look and applies it on a later step, it never
// reads module files itself (a newly loaded DLL is read whole for SET's name). Tick thread only, but for on_unload.
kset::LookWorker g_look;
bool g_look_wanted = false;  // a re-check is due and no look has started for it yet (tick thread)
bool g_external_runner = false;
// Passive because the inventory could not be read, not because another runtime was seen: the gate keeps looking, and a
// clean inventory makes the runner active again (its detour stays installed while passive, passing every slice on).
// Tick thread; status() reads it under g_sys_mu.
bool g_runner_unsure = false;
// external_runner(): the two flags above, for any thread (and the startup check's verdict, which sets neither).
std::atomic<uint32_t> g_external_state{0};
void publish_external() { g_external_state.store(external_state(g_external_runner, g_runner_unsure), std::memory_order_release); }
// kiln.world's wrap_original (v4): the game's update behind a program-table entry kiln.world swapped, else 0. Set at
// on_ready, read by the runner detour.
std::atomic<uint64_t (KILN_CALL*)(uintptr_t)> g_wrap_original{nullptr};

// Requested update-function hooks, separate from the slice runner so callbacks get its actual ProgramContext.
constexpr size_t kMaxSystemHooks = 64;
struct SystemHook {
    uint64_t fn = 0;
    SystemHookCallbacks callbacks;
    kiln::RawHook detour;
};
std::array<std::atomic<std::shared_ptr<SystemHook>>, kMaxSystemHooks> g_hooks;
std::mutex g_hooks_mu;
KilnHandle g_next_hook = 1;
bool g_retained_updates = false;
std::atomic<bool> g_have_step{false};
// t_system_callback (a system_hook callback runs on this thread) is system_hooks.h's, so its host test sees it.

// Events
int64_t g_ev_map = 0, g_ev_streams = 0, g_storage = 0;  // world.storage: Kiln's world pointer -> the ECS storage
bool g_events_ok = false;
constexpr uint64_t kStreamStride = 0x48, kStreamCount = 8, kPosters = 0x70;

void logf(int level, const char* fmt, ...) {
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    const int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    g_api->log(g_owner, level, KilnStr{buf, n < 0 ? 0 : std::min<size_t>(static_cast<size_t>(n), sizeof buf - 1)});
}
KilnStr ks(std::string_view s) { return KilnStr{s.data(), s.size()}; }
std::string_view sv(KilnStr s) { return s.ptr ? std::string_view(s.ptr, s.len) : std::string_view(); }

// Boot only (image_of_process): VirtualQuery walks the whole region around an address to say how far it reaches.
bool process_range(uint64_t address, uint64_t size) {
    if (!address || size > UINTPTR_MAX - address) return false;
    const uint64_t end = address + size;
    while (address < end) {
        MEMORY_BASIC_INFORMATION mbi{};
        if (!VirtualQuery(reinterpret_cast<const void*>(address), &mbi, sizeof mbi) || mbi.State != MEM_COMMIT ||
            (mbi.Protect & (PAGE_GUARD | PAGE_NOACCESS))) return false;
        const DWORD p = mbi.Protect & 0xff;
        const bool readable = p == PAGE_READONLY || p == PAGE_READWRITE || p == PAGE_WRITECOPY ||
                              p == PAGE_EXECUTE_READ || p == PAGE_EXECUTE_READWRITE || p == PAGE_EXECUTE_WRITECOPY;
        if (!readable) return false;
        const uint64_t begin = reinterpret_cast<uint64_t>(mbi.BaseAddress);
        if (mbi.RegionSize > UINT64_MAX - begin || begin + mbi.RegionSize <= address) return false;
        address = std::min(end, begin + mbi.RegionSize);
    }
    return true;
}
// Game memory under a structured-exception guard: false instead of a crash for a wrong pointer. No system call and no
// cost while nothing faults, whatever the size of the heap around the address. No object with a destructor lives in the
// guarded frames.
bool guarded_copy(void* dst, const void* src, size_t n) noexcept {
    __try {
        std::memcpy(dst, src, n);
        return true;
    } __except (kiln::pages::memory_fault(GetExceptionInformation())) {
        return false;
    }
}
// Event streams and mod buffers have no runner-argument lifetime guarantee.
// An x64 load can succeed even on PAGE_EXECUTE. Keep the original protection table.
struct ProcessMemory {
    static bool allowed(uint64_t address, size_t size, DWORD mask) {
        if (!address || size > UINTPTR_MAX - address) return false;
        while (size) {
            DWORD protection = 0;
            const size_t take = std::min(size, kiln::pages::protection_at(address, protection));
            if (!take || (protection & PAGE_GUARD) || !(protection & mask)) return false;
            size -= take;
            address += take;
        }
        return true;
    }
    static constexpr DWORD writable_pages = PAGE_READWRITE | PAGE_WRITECOPY | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY;
    bool read(uint64_t address, void* out, size_t size) const {
        return out && allowed(address, size, writable_pages | PAGE_READONLY | PAGE_EXECUTE_READ) &&
               guarded_copy(out, reinterpret_cast<const void*>(address), size);
    }
    bool writable(uint64_t address, uint64_t size) const {
        return allowed(address, size, writable_pages);
    }
    bool write(uint64_t address, const void* data, size_t size) const {
        if (!writable(address, size)) return false;
        std::atomic_thread_fence(std::memory_order_release);  // an earlier write (an event's record) stays earlier
        return guarded_copy(reinterpret_cast<void*>(address), data, size);
    }
};
const ProcessMemory g_memory;
bool snapshot_readable(uint64_t address, uint64_t size) {
    auto it = std::upper_bound(g_image_readable.begin(), g_image_readable.end(), address,
                              [](uint64_t a, const Range& r) { return a < r.lo; });
    return it != g_image_readable.begin() && std::prev(it)->has(address, size);
}

bool image_of_process(Image& im) {
    const auto base = reinterpret_cast<uint64_t>(GetModuleHandleW(nullptr));
    IMAGE_DOS_HEADER dos{};
    IMAGE_NT_HEADERS64 nt{};
    uint64_t nt_at, sections;
    if (!g_memory.read(base, &dos, sizeof dos) || dos.e_magic != IMAGE_DOS_SIGNATURE || dos.e_lfanew < sizeof dos ||
        !add_address(base, static_cast<uint64_t>(dos.e_lfanew), nt_at) || !g_memory.read(nt_at, &nt, sizeof nt) ||
        nt.Signature != IMAGE_NT_SIGNATURE || nt.OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC ||
        nt.FileHeader.Machine != IMAGE_FILE_MACHINE_AMD64 || nt.FileHeader.SizeOfOptionalHeader < sizeof(IMAGE_OPTIONAL_HEADER64) ||
        !nt.FileHeader.NumberOfSections || nt.FileHeader.NumberOfSections > 96 ||
        nt.OptionalHeader.SizeOfImage < 0x1000 || nt.OptionalHeader.SizeOfImage > 1024 * 1024 * 1024 ||
        !add_address(nt_at, 24ull + nt.FileHeader.SizeOfOptionalHeader, sections)) return false;
    im.base = base;
    im.all = {base, base + nt.OptionalHeader.SizeOfImage};
    if (im.all.hi < base || !im.all.has(nt_at, sizeof nt) ||
        !im.all.has(sections, uint64_t(nt.FileHeader.NumberOfSections) * sizeof(IMAGE_SECTION_HEADER))) return false;
    // Copy committed readable regions once. All later metadata reads use this immutable, bounded snapshot; a
    // missing/guard page cannot fault the scanner or leave a borrowed pointer into mutable executable memory.
    g_image_bytes.assign(nt.OptionalHeader.SizeOfImage, 0);
    for (uint64_t at = base; at < im.all.hi;) {
        MEMORY_BASIC_INFORMATION mbi{};
        if (!VirtualQuery(reinterpret_cast<const void*>(at), &mbi, sizeof mbi)) return false;
        const uint64_t mb = reinterpret_cast<uint64_t>(mbi.BaseAddress);
        if (mbi.RegionSize > UINT64_MAX - mb || mb + mbi.RegionSize <= at) return false;
        const uint64_t end = std::min(im.all.hi, mb + mbi.RegionSize);
        if (process_range(at, end - at) && guarded_copy(g_image_bytes.data() + (at - base), reinterpret_cast<const void*>(at), end - at)) {
            if (!g_image_readable.empty() && g_image_readable.back().hi == at) g_image_readable.back().hi = end;
            else g_image_readable.push_back({at, end});
        }
        at = end;
    }
    im.mem = g_image_bytes.data();
    im.readable = &snapshot_readable;
    for (unsigned i = 0; i < nt.FileHeader.NumberOfSections; ++i) {
        IMAGE_SECTION_HEADER sec{};
        const uint64_t address = sections + uint64_t(i) * sizeof sec;
        if (!im.has(address, sizeof sec)) return false;
        std::memcpy(&sec, im.at(address), sizeof sec);
        const uint64_t length = sec.Misc.VirtualSize;
        if (!length || sec.VirtualAddress > nt.OptionalHeader.SizeOfImage ||
            length > nt.OptionalHeader.SizeOfImage - sec.VirtualAddress) return false;
        const Range r{base + sec.VirtualAddress, base + sec.VirtualAddress + length};
        if (!std::memcmp(sec.Name, ".text\0\0\0", 8)) im.text = r;
        if (!std::memcmp(sec.Name, ".rdata\0\0", 8)) im.rdata = r;
    }
    return im.valid();
}

std::string_view tname(uint64_t t) { return str_at(g_im, t + td::name); }
std::string_view tqname(uint64_t t) { return str_at(g_im, t + td::qname); }
const KilnType* handle(uint64_t t) { return reinterpret_cast<const KilnType*>(t); }
uint64_t raw(const KilnType* t) { return reinterpret_cast<uint64_t>(t); }
bool known(const KilnType* t) { return t && g_index_of.count(raw(t)); }

void index_types() {
    for (uint32_t i = 0; i < g_tt.count; ++i) {
        const uint64_t t = g_im.q(g_tt.table + 8ull * i);
        g_index_of[t] = i;
        unique_insert(g_by_hash, g_im.d(t + td::hash), t);
        const std::string_view qn = tqname(t), n = tname(t);
        g_by_qname.emplace(qn, t);
        auto add = [&](std::unordered_map<std::string_view, uint64_t>& m) {
            unique_insert(m, n, t);
        };
        add(g_by_short);
        if (qn.rfind("keen::ds::", 0) != 0) add(g_by_short_nods);
    }
}

// ---- types ----
KilnResult KILN_CALL status(KilnTypesStatus* out) {
    if (!out || out->size < sizeof(KilnTypesStatus)) return KILN_ERR_INVALID_ARGUMENT;
    out->types = g_tt.error.empty() && g_tt.count != 0;
    out->systems = g_systems_ok;
    out->events = g_events_ok;

    out->type_count = g_tt.count;
    out->component_count = g_tt.component_count;
    out->event_type_count = g_tt.event_count;
    out->system_count = static_cast<uint32_t>(g_sys.size());
    out->systems_off = g_off_count.load();
    std::lock_guard lock(g_sys_mu);
    LARGE_INTEGER now{};
    if (g_profile.active) QueryPerformanceCounter(&now);
    out->profiling = g_profile.active;
    out->profile_seconds = g_profile.seconds(now.QuadPart, g_qpf);
    out->detail = !g_external_runner ? ks(g_prof_note ? *g_prof_note : g_detail)
                  : g_runner_unsure  ? ks("the loaded modules could not be read (kiln.log says why); system runner passive until a check reads them")
                                     : ks("native SET detected; system runner passive until exit");
    return KILN_OK;
}
uint32_t KILN_CALL type_count() { return g_tt.error.empty() ? g_tt.count : 0; }
const KilnType* KILN_CALL type_at(uint32_t i) { return i < type_count() ? handle(g_im.q(g_tt.table + 8ull * i)) : nullptr; }
const KilnType* KILN_CALL type_by_hash(uint32_t h) {
    auto it = g_by_hash.find(h);
    return it == g_by_hash.end() ? nullptr : handle(it->second);
}
const KilnType* KILN_CALL type_by_name(KilnStr name) {
    const std::string_view n = sv(name);
    if (n.empty()) return nullptr;
    if (n.find("::") != std::string_view::npos) {
        auto it = g_by_qname.find(n);
        return it == g_by_qname.end() ? nullptr : handle(it->second);
    }
    if (auto it = g_by_qname.find(std::string("keen::ecs::") + std::string(n)); it != g_by_qname.end()) return handle(it->second);
    for (auto* m : {&g_by_short_nods, &g_by_short}) {
        auto it = m->find(n);
        if (it != m->end()) return it->second ? handle(it->second) : nullptr;
    }
    return nullptr;
}
KilnResult KILN_CALL type_info(const KilnType* type, KilnTypeInfo* out) {
    if (!out || out->size < sizeof(KilnTypeInfo)) return KILN_ERR_INVALID_ARGUMENT;
    if (!known(type)) return KILN_ERR_NOT_FOUND;
    const uint64_t t = raw(type);
    out->index = g_index_of[t];
    out->name = ks(tname(t));
    out->qualified_name = ks(tqname(t));
    out->type_size = g_im.d(t + td::size);
    if (out->type_size > 16 * 1024 * 1024 || g_im.d(t + td::count) > 65536 ||
        !scalar_layout(g_im.b(t + td::kind), out->type_size)) return KILN_ERR_NOT_FOUND;
    out->alignment = g_im.w(t + td::align);
    out->kind = g_im.b(t + td::kind);
    out->flags = g_im.b(t + td::flags);
    out->hash = g_im.d(t + td::hash);
    out->field_count = g_im.d(t + td::count);
    const uint64_t inner = g_im.q(t + td::inner);
    out->inner = g_index_of.count(inner) ? handle(inner) : nullptr;
    const uint64_t dp = g_im.q(t + td::defaults), dn = g_im.q(t + td::defaults + 8);
    out->defaults = dp && dn == out->type_size && g_im.has(dp, dn) ? g_im.at(dp) : nullptr;
    return KILN_OK;
}
KilnResult KILN_CALL type_field(const KilnType* type, uint32_t index, KilnTypeField* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    if (!known(type)) return KILN_ERR_NOT_FOUND;
    const uint64_t e = field_entry(g_im, raw(type), index);
    if (!e) return KILN_ERR_NOT_FOUND;
    out->name = ks(str_at(g_im, e));
    const uint64_t ft = g_im.q(e + td::field_type);
    out->type = g_index_of.count(ft) ? handle(ft) : nullptr;
    out->offset = g_im.q(e + td::field_offset);
    return out->type ? KILN_OK : KILN_ERR_NOT_FOUND;
}
KilnResult KILN_CALL type_enum(const KilnType* type, uint32_t index, KilnStr* name, int64_t* value) {
    if (!known(type)) return KILN_ERR_NOT_FOUND;
    const uint64_t e = enum_entry(g_im, raw(type), index);
    if (!e) return KILN_ERR_NOT_FOUND;
    if (name) *name = ks(str_at(g_im, e));
    if (value) *value = static_cast<int64_t>(g_im.q(e + td::enum_value));
    return KILN_OK;
}
uint32_t KILN_CALL component_type_count() { return g_tt.component_count; }
const KilnType* KILN_CALL component_type_at(uint32_t i) {
    return i < g_tt.component_count ? handle(g_im.q(g_tt.components + 8ull * i)) : nullptr;
}
uint32_t KILN_CALL event_type_count() { return g_tt.event_count; }
const KilnType* KILN_CALL event_type_at(uint32_t i) {
    return i < g_tt.event_count ? handle(g_im.q(g_tt.events + 8ull * i)) : nullptr;
}
// Any thread: g_impact and the image snapshot are fixed once kiln_plugin_main returned.
KilnResult KILN_CALL type_impact_name(const KilnType* type, char* out, size_t cap, size_t* required) {
    if (!required || (cap && !out)) return KILN_ERR_INVALID_ARGUMENT;
    *required = 0;
    if (!g_impact.ok) return KILN_ERR_UNAVAILABLE;
    if (!known(type)) return KILN_ERR_NOT_FOUND;
    std::string_view s;
    if (impact_name_at(g_im, raw(type), s) == ImpactField::malformed) return KILN_ERR_NOT_FOUND;
    *required = s.size();
    if (cap < s.size()) return KILN_ERR_BUFFER_TOO_SMALL;
    if (!s.empty()) std::memcpy(out, s.data(), s.size());
    return KILN_OK;
}

// ---- systems ----
bool publish_system_switches();
void KILN_CALL noop(void*);
// The core API has no direct owner-liveness query (a post to a revoked owner fails, and a post to a live one queues a
// task), so revoked owners are probed from the tick thread at most once per second (on_pre), never per job or per tick.
bool reap_due() {
    static std::chrono::steady_clock::time_point next{};
    const auto now = std::chrono::steady_clock::now();
    if (now < next) return false;
    next = now + std::chrono::seconds(1);
    return true;
}
bool owner_revoked(KilnOwner owner) { return g_api->post(owner, &noop, nullptr) == KILN_ERR_REVOKED; }
// The running runner call's own records: its slice (rdx), the slice's program-table entry (+0x10), that entry's update
// (+0x28), and the world's storage (rcx; its kind byte at +8). The game's runner reads them for the same call, so they
// are alive while runner_before runs. Every slice of every program comes through here on every job thread, so nothing
// here may ask the system about the memory first: VirtualQuery walks every page after the address that shares its
// attributes (milliseconds in the game's heap) under a lock all threads share.
template<class T> bool read_live(const void* base, uint64_t offset, T& value) noexcept {
    uint64_t at;
    return base && add_address(reinterpret_cast<uintptr_t>(base), offset, at) && sizeof value <= UINTPTR_MAX - at &&
           guarded_copy(&value, reinterpret_cast<const void*>(at), sizeof value);
}
int64_t sys_index_of_slice(const void* slice) {
    const void* entry = nullptr;
    uint64_t fn = 0;
    if (!read_live(slice, 0x10, entry) || !read_live(entry, 0x28, fn)) return -1;
    const uint64_t prog = reinterpret_cast<uint64_t>(entry);
    fn = program_update(prog, fn, g_wrap_original.load(std::memory_order_acquire));  // a wrapped program keeps its name
    auto it = std::lower_bound(g_sys_by_fn.begin(), g_sys_by_fn.end(), std::pair<uint64_t, uint32_t>{fn, 0});
    return it != g_sys_by_fn.end() && it->first == fn ? int64_t(it->second) : -1;
}

struct RunnerProfFrame {
    void* storage = nullptr;
    void* slice = nullptr;
    uint64_t index = 0;
    uint64_t worker = 0;
    uintptr_t caller = 0;
    uint64_t generation = 0;
    int64_t start_qpc = 0;
    int64_t system = -1;   // resolved at entry: runner_after reads no game memory
    uint8_t kind = 255;    // the world's
    uint32_t calls = 0;    // a timed call: how many it stands for (ProfileCostGuard), else 0
    int64_t cost = 0;      // a timed call: what runner_before spent
};
constexpr size_t kRunnerStackCap = 16;
thread_local RunnerProfFrame t_runner_stack[kRunnerStackCap]{};
thread_local size_t t_runner_depth = 0;

// g_sys_mu held. True once the core has dropped this service's runner subscriptions after a fault: never armed again.
bool g_runner_dropped = false;
// Set by runner_disabled, on the faulting job worker outside the core's locks: the core switched a runner subscription
// off after a fault (one owner's pair on one function goes together). The next sync (g_sys_mu) latches g_runner_dropped.
std::atomic<bool> g_runner_faulted{false};
void runner_disabled(KilnHandle) { g_runner_faulted.store(true, std::memory_order_release); }

// g_sys_mu held. Latches g_runner_dropped and says it once.
void note_runner_dropped() {
    if (g_runner_dropped) return;
    g_runner_dropped = true;
    logf(KILN_LOG_WARN, "types/ProgramRunner: the core switched this service's subscriptions off after a fault; system "
         "switches and profiling stay unavailable until restart");
}

// g_sys_mu held. Unsubscribes h and zeroes it; NOT_FOUND means the core had already switched it off (it, or its pair,
// faulted: kiln_gate_functions.h "Faults"; caught here should runner_disabled not have run).
void drop_runner_sub(const KilnGateFunctionsApi* api, KilnHandle& h) {
    if (!h) return;
    if (api && api->unsubscribe(h) == KILN_ERR_NOT_FOUND) note_runner_dropped();
    h = 0;
}

void revoke_runner() {
    const auto* api = gf::bound();
    drop_runner_sub(api, g_runner_before);
    drop_runner_sub(api, g_runner_after);
}

void runner_before(gf::types::programRunner::BeforeEvent& ev) {
    const bool switching = g_off_count.load(std::memory_order_acquire) != 0;
    const uint64_t state = g_prof_state.load(std::memory_order_acquire);
    const bool profiling = profile_state_active(state) && !g_prof_cost.paused();
    if (!switching && !profiling) return;
    uint32_t calls = 0;
    LARGE_INTEGER entered{};
    if (profiling && ProfileCostGuard::due(calls, profile_state_generation(state))) QueryPerformanceCounter(&entered);
    const int64_t i = sys_index_of_slice(ev.slice);
    // g_off is republished whenever an owner's request changes or a revoked owner is reaped (on_pre)
    if (switching && i >= 0 && g_off[size_t(i)].load(std::memory_order_relaxed)) {
        ev.cancel();
        return;
    }
    if (!profiling) return;
    const uint64_t generation = profile_state_generation(state);
    // Discard stale frames from an earlier profile session whose runner_after was unsubscribed while in flight.
    while (t_runner_depth > 0 && t_runner_stack[t_runner_depth - 1].generation != generation) --t_runner_depth;
    if (t_runner_depth >= kRunnerStackCap) return;
    uint8_t kind = 255;
    read_live(ev.storage, 8, kind);
    LARGE_INTEGER a{};
    QueryPerformanceCounter(&a);
    t_runner_stack[t_runner_depth++] =
        RunnerProfFrame{ev.storage, ev.slice, ev.index, ev.worker, ev.caller(), generation, a.QuadPart,
                        i, kind, calls, calls ? a.QuadPart - entered.QuadPart : 0};
}

void runner_after(gf::types::programRunner::AfterEvent& ev) {
    if (t_runner_depth == 0) return;
    const RunnerProfFrame& top = t_runner_stack[t_runner_depth - 1];
    if (top.storage != ev.storage || top.slice != ev.slice || top.index != ev.index || top.worker != ev.worker ||
        top.caller != ev.caller()) {
        return;
    }
    const RunnerProfFrame frame = top;
    --t_runner_depth;
    if (!runner_call_charged(ev.cancelled(), ev.unwinding())) return;
    if (!profile_state_accepts(g_prof_state.load(std::memory_order_acquire), frame.generation)) return;
    LARGE_INTEGER b{};
    QueryPerformanceCounter(&b);
    // Drain samples as well as counters. An old worker must never stop a new profile.
    const ProfileWriterGate::Guard writer(g_prof_writers);
    if (!profile_state_accepts(g_prof_state.load(std::memory_order_seq_cst), frame.generation)) return;
    if (frame.system >= 0) {
        const size_t i = size_t(frame.system);
        g_calls[i].fetch_add(1, std::memory_order_relaxed);
        g_ticks[i].fetch_add(uint64_t(std::max<int64_t>(0, b.QuadPart - frame.start_qpc)), std::memory_order_relaxed);
        if (frame.kind < 8) g_kinds[i].fetch_or(uint8_t(1u << frame.kind), std::memory_order_relaxed);
    }
    if (frame.calls) {
        LARGE_INTEGER c{};
        QueryPerformanceCounter(&c);
        g_prof_cost.observe(frame.kind, frame.cost + (c.QuadPart - b.QuadPart), frame.calls, c.QuadPart, g_qpf);
    }
}

// g_sys_mu held. Keeps types.programRunner subscriptions armed only while needed:
//  - runner_before: while g_off_count > 0 or profiling is active.
//  - runner_after:  only while profiling is active.
// Always subscribes after before before when enabling both, and unsubscribes before before after when disabling.
bool sync_runner_subs() {
    const RunnerSubsWanted want =
        runner_subs_wanted(g_systems_ok.load(std::memory_order_acquire),
                           g_off_count.load(std::memory_order_acquire), g_profile.active);
    if (g_runner_faulted.load(std::memory_order_acquire)) note_runner_dropped();
    if (g_runner_dropped) {  // the faulted callback is not subscribed again
        const auto* api = gf::bound();
        drop_runner_sub(api, g_runner_before);
        drop_runner_sub(api, g_runner_after);
        return runner_subs_satisfiable(want, true);
    }
    bool added_after = false;
    if (want.after && !g_runner_after) {
        auto sub = gf::types::programRunner::after<&runner_after>(g_owner, 0, 0, "types/ProgramRunner", &runner_disabled);
        if (!sub) return false;
        g_runner_after = sub.release();
        added_after = true;
    }
    if (want.before && !g_runner_before) {
        auto sub = gf::types::programRunner::before<&runner_before>(g_owner, 0, 0, "types/ProgramRunner", &runner_disabled);
        if (!sub) {
            if (added_after) drop_runner_sub(gf::bound(), g_runner_after);
            return false;
        }
        g_runner_before = sub.release();
    }
    // Before goes before after, so an in-flight call's after still finds its frame. A NOT_FOUND here means the core
    // had dropped both after a fault: the request that wanted them off still succeeds, and nothing is armed again.
    const auto* api = gf::bound();
    if (!want.before) drop_runner_sub(api, g_runner_before);
    if (!want.after) drop_runner_sub(api, g_runner_after);
    return true;
}

// Only the callback frame holds SEH: no C++ destructors can be skipped by a structured exception.
bool guarded_system_hook(KilnSystemHookFn fn, void* ctx, void* user) {
    const bool previous = enter_system_callback();
    __try { fn(ctx, user); leave_system_callback(previous); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { leave_system_callback(previous); return false; }
}
void call_system_hook(size_t index, void* ctx) {
    auto hook = g_hooks[index].load(std::memory_order_acquire);
    if (!hook) return; // published before enable, never reclaimed while the process runs
    run_system_update(hook->callbacks,ctx,[&](void* context) {
        // The continuation is immutable and retained: keep parallel worlds/slices parallel.
        hook->detour.original<void (*)(void*)>()(context);
    },[](KilnSystemHookFn callback,void* context,void* user,KilnHandle handle) {
        if (guarded_system_hook(callback,context,user)) return true;
        logf(KILN_LOG_ERROR,"system hook %llu: callback faulted; disabled",static_cast<unsigned long long>(handle));
        return false;
    });
}
template<size_t I> void system_hook_trampoline(void* ctx) { call_system_hook(I, ctx); }
template<size_t... I> constexpr auto system_hook_trampolines(std::index_sequence<I...>) {
    return std::array<void (*)(void*), sizeof...(I)>{&system_hook_trampoline<I>...};
}
constexpr auto kSystemHookTrampolines = system_hook_trampolines(std::make_index_sequence<kMaxSystemHooks>{});
bool may_change_system_hooks() { return !t_system_callback && (!g_have_step.load() || g_api->on_tick_thread()); }
KilnResult KILN_CALL system_hook(KilnOwner owner, uint32_t index, KilnSystemHookFn before,
                                KilnSystemHookFn after, void* user, KilnHandle* out) {
    if (out) *out = 0;
    if (!g_systems_ok) return KILN_ERR_UNAVAILABLE;
    if (!may_change_system_hooks()) return KILN_ERR_WRONG_THREAD;
    if (!owner || (!before && !after) || !out) return KILN_ERR_INVALID_ARGUMENT;
    if (index >= g_sys.size()) return KILN_ERR_NOT_FOUND;
    if (g_api->post(owner, &noop, nullptr) == KILN_ERR_REVOKED) return KILN_ERR_REVOKED;
    std::lock_guard lock(g_hooks_mu);
    const int chosen = system_hook_slot<kMaxSystemHooks>(g_sys[index].fn,[](size_t i) {
        const auto hook=g_hooks[i].load();
        const auto id = hook ? hook->callbacks.identity() : SystemHookIdentity{};
        return SystemHookSlot{hook?hook->fn:0,id.handle && !kiln::retire::gone(id.owner)};
    });
    if (chosen<0) return chosen==-2?KILN_ERR_INVALID_ARGUMENT:KILN_ERR_UNAVAILABLE;
    const size_t slot=static_cast<size_t>(chosen);
    auto hook=g_hooks[slot].load();
    if (!hook) {
        hook=std::make_shared<SystemHook>();
        hook->fn=g_sys[index].fn;
        HMODULE pin=nullptr;
        if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_PIN|GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
                reinterpret_cast<LPCWSTR>(&call_system_hook),&pin)) return KILN_ERR_UNAVAILABLE;
        // Publish the slot before its link can be reached: a world's thread entering the trampoline finds the hook,
        // and install() writes the continuation before the link is live.
        g_hooks[slot].store(hook,std::memory_order_release);
        if (!hook->detour.install(g_api,g_owner,static_cast<uintptr_t>(hook->fn),
                reinterpret_cast<void*>(kSystemHookTrampolines[slot]),"types/system-update")) {
            g_hooks[slot].store({});
            return KILN_ERR_UNAVAILABLE;
        }
        g_retained_updates=true;
    }
    const KilnHandle handle=g_next_hook++;
    if (!hook->callbacks.bind(owner,handle,before,after,user))
        return kiln::retire::gone(owner) ? KILN_ERR_REVOKED : KILN_ERR_INVALID_ARGUMENT;
    *out=handle;
    return KILN_OK;
}
KilnResult KILN_CALL system_unhook(KilnHandle handle) {
    if (t_system_callback) return KILN_ERR_WRONG_THREAD;
    std::lock_guard registry_lock(g_hooks_mu);
    for (auto& slot:g_hooks) {
        auto hook=slot.load();
        if (hook && hook->callbacks.retire(handle)) return KILN_OK;
    }
    return KILN_ERR_NOT_FOUND;
}
void release_system_hooks(KilnOwner owner, bool all = false) {
    std::vector<KilnHandle> handles;
    { std::lock_guard lock(g_hooks_mu);
      for (auto& slot:g_hooks) { auto h=slot.load(); if (!h) continue; const auto id=h->callbacks.identity();
          if (id.handle && (all || id.owner==owner)) handles.push_back(id.handle); } }
    for (auto handle : handles) system_unhook(handle);
}
void reap_system_hooks() {  // tick thread, when reap_due(): no allocation
    std::array<KilnHandle, kMaxSystemHooks> handles{};
    size_t n = 0;
    { std::lock_guard lock(g_hooks_mu);
      for (auto& slot : g_hooks) { auto h = slot.load();
        if (h) { const auto id=h->callbacks.identity();
          if (id.handle && owner_revoked(id.owner)) handles[n++] = id.handle; } } }
    for (size_t i = 0; i < n; ++i) system_unhook(handles[i]);
}

uint32_t KILN_CALL system_count() { return static_cast<uint32_t>(g_sys.size()); }
KilnResult KILN_CALL system_info(uint32_t i, KilnSystemInfo* out) {
    if (!out || out->size < sizeof(KilnSystemInfo)) return KILN_ERR_INVALID_ARGUMENT;
    if (i >= g_sys.size()) return KILN_ERR_NOT_FOUND;
    std::lock_guard lock(g_sys_mu);
    out->index = i;
    out->name = ks(g_sys[i].name);
    out->rva = g_sys[i].fn - g_im.base;
    out->enabled = !g_off[i].load();
    out->world_kinds = g_kinds[i].load();
    out->calls = g_calls[i].load();
    out->ms = double(g_ticks[i].load()) * 1000.0 / double(g_qpf);
    return KILN_OK;
}
int32_t KILN_CALL system_find(KilnStr name) {
    const std::string_view n = sv(name);
    auto it = std::lower_bound(g_sys.begin(), g_sys.end(), n, [](const System& s, std::string_view x) { return s.name < x; });
    if (it == g_sys.end() || it->name != n || (std::next(it) != g_sys.end() && std::next(it)->name == n)) return -1;
    return int32_t(it - g_sys.begin());
}
void publish_disabled() { // g_sys_mu held
    uint32_t count = 0;
    for (size_t i = 0; i < g_sys.size(); ++i) {
        const bool off = g_system_owners.disabled.count(static_cast<uint32_t>(i)) != 0;
        g_off[i].store(off, std::memory_order_relaxed);
        count += off;
    }
    g_off_count.store(count, std::memory_order_release);
}
bool publish_system_switches() { // g_sys_mu held
    publish_disabled();
    return sync_runner_subs();
}
void KILN_CALL noop(void*) {}
KilnResult KILN_CALL system_set_enabled(KilnOwner owner, uint32_t i, bool enabled) {
    if (!g_systems_ok) return KILN_ERR_UNAVAILABLE;
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (i >= g_sys.size()) return KILN_ERR_NOT_FOUND;
    if (!owner) return KILN_ERR_INVALID_ARGUMENT;
    if (!enabled && !can_disable(g_sys, i)) return KILN_ERR_UNAVAILABLE;
    if (g_api->post(owner, &noop, nullptr) == KILN_ERR_REVOKED) return KILN_ERR_REVOKED;
    std::lock_guard lock(g_sys_mu);
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    const bool had_owner =
        g_system_owners.disabled.count(i) != 0 && g_system_owners.disabled[i].count(owner) != 0;
    g_system_owners.set(owner, i, enabled);
    if (!publish_system_switches()) {
        if (!enabled && !had_owner) {
            g_system_owners.set(owner, i, true);
            (void)publish_system_switches();
        }
        return KILN_ERR_UNAVAILABLE;
    }
    logf(enabled ? KILN_LOG_INFO : KILN_LOG_WARN, "system %.*s %s request (owner %llu); %u off", int(g_sys[i].name.size()),
         g_sys[i].name.data(), enabled ? "on" : "off", static_cast<unsigned long long>(owner), g_off_count.load());
    return KILN_OK;
}
KilnResult KILN_CALL system_release_owner(KilnOwner owner) {
    if (!may_change_system_hooks()) return KILN_ERR_WRONG_THREAD;
    release_system_hooks(owner);
    std::lock_guard lock(g_sys_mu);
    g_system_owners.release(owner);
    (void)publish_system_switches();
    return KILN_OK;
}
void finish_retirement(KilnOwner owner) {
    release_system_hooks(owner);
    std::lock_guard lock(g_sys_mu);
    if (g_systems_ok) (void)sync_runner_subs();
}

void KILN_CALL owner_retiring(KilnOwner owner, void*) {
    // The hooks may be executing on a joined client, with no server Pre. Marking also releases their
    // claims for the next bind. Do not take a hook's callback lock or drain runner subscriptions here.
    kiln::retire::mark(owner);
    std::lock_guard lock(g_sys_mu);
    if (g_system_owners.reap([owner](KilnOwner o) { return o != owner; })) publish_disabled();
    kiln::retire::defer<&finish_retirement>(g_api, g_owner, owner);
}

void guard_step(uint32_t kind);  // the profiler's own cost, judged once a step (below)
void KILN_CALL on_pre(const KilnTickInfo*, void*) {
    g_have_step = true;
    guard_step(KILN_WORLD_SERVER);
    const bool reap = reap_due();
    if (reap) reap_system_hooks();
    std::string conflict;
    std::optional<kset::Inspection> taken;
    if (g_systems_ok || g_runner_unsure) {
        if (g_modules.due() || g_conflicts.retry_due()) g_look_wanted = true;
        if (g_look_wanted || g_look.finished()) {
            // A finished look first; a load since it started keeps a look wanted, started on a later step.
            taken = g_look.take();
            if (!taken && g_look_wanted && !g_look.running()) {
                g_look_wanted = false;
                if (!g_look.start()) taken = kset::inspect_runtime();  // no thread for it: this look runs here, as before
            }
        }
    }
    if (taken) {
        const kset::Inspection& seen = *taken;
        conflict = g_conflicts.judge(seen, GetTickCount64());
        if (g_runner_unsure) {  // already passive: only a clean look (back on) or a seen runtime (for good) changes that
            if (seen.state == kset::Inventory::clean) {
                {
                    std::lock_guard lock(g_sys_mu);
                    g_runner_unsure = false;
                    g_external_runner = false;
                    publish_external();
                }
                g_systems_ok = true;
                logf(KILN_LOG_INFO, "native SET check: the loaded modules were read again (%zu modules, no SET): "
                     "system runner active again; switch and hook requests made before it went passive must be made again", seen.modules);
            } else if (seen.state == kset::Inventory::foreign) {
                {
                    std::lock_guard lock(g_sys_mu);
                    g_runner_unsure = false;
                    publish_external();
                }
                logf(KILN_LOG_WARN, "native SET check: %s: runner left passive until exit", conflict.c_str());
            }
            return;
        }
    }
    if (!conflict.empty()) {
        const bool unsure = g_conflicts.cannot_tell();
        {
        std::lock_guard lock(g_sys_mu);
        LARGE_INTEGER now{};
        QueryPerformanceCounter(&now);
        if (!displace_runner(true, g_external_runner, g_system_owners, g_profile, now.QuadPart)) return;
        g_runner_unsure = unsure;
        publish_external();
        g_systems_ok = false;
        g_prof_state.store(profile_state_word(g_profile.generation, false), std::memory_order_seq_cst);
        g_prof_writers.drain();
        (void)publish_system_switches();
        }
        release_system_hooks(0,true);
        // A later MinHook can retain our trampoline. Keep this now-passive adapter mapped until process exit;
        // restoring the entry or unloading its code here would invalidate the other runtime's hook chain.
        HMODULE pin = nullptr;
        GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, reinterpret_cast<LPCWSTR>(&runner_before), &pin);
        if (unsure)
            logf(KILN_LOG_WARN, "native SET check: %s: systems restored, runner passive until a check reads the loaded "
                 "modules again (looked at every %llu s)", conflict.c_str(),
                 static_cast<unsigned long long>(kset::ConflictGate::passive_retry_ms / 1000));
        else
            logf(KILN_LOG_WARN, "native SET check: %s: systems restored, runner left passive until exit", conflict.c_str());
        return;
    }
    if (!reap || !g_off_count.load(std::memory_order_acquire)) return;
    std::lock_guard lock(g_sys_mu);
    if (g_system_owners.reap([](KilnOwner owner) { return !owner_revoked(owner); })) publish_system_switches();
}
void KILN_CALL on_world(const KilnWorldEvent* event, void*) {
    if (!event || event->kind != KILN_WORLD_SERVER || event->event != KILN_WORLD_STOPPING) return;
    std::lock_guard lock(g_sys_mu);
    g_system_owners.disabled.clear();
    publish_system_switches();
}

KilnResult set_profile_locked(bool on) {  // g_sys_mu held, the runner is kiln.types'
    LARGE_INTEGER n{};
    QueryPerformanceCounter(&n);
    g_prof_state.store(profile_state_word(g_profile.generation, false), std::memory_order_seq_cst);
    g_prof_writers.drain();
    if (on) {
        const ProfileSession saved = g_profile;
        g_profile.set(true, n.QuadPart);
        if (!sync_runner_subs()) {
            g_profile = saved;
            (void)sync_runner_subs();
            g_prof_state.store(profile_state_word(g_profile.generation, saved.active), std::memory_order_seq_cst);
            return KILN_ERR_UNAVAILABLE;
        }
        for (size_t i = 0; i < g_sys.size(); ++i) {
            g_calls[i].store(0, std::memory_order_relaxed);
            g_ticks[i].store(0, std::memory_order_relaxed);
            g_kinds[i].store(0, std::memory_order_relaxed);
        }
        g_prof_cost.reset(n.QuadPart);
        g_prof_note = nullptr;
        g_prof_state.store(profile_state_word(g_profile.generation, true), std::memory_order_seq_cst);
    } else {
        g_profile.set(false, n.QuadPart);
        g_prof_state.store(profile_state_word(g_profile.generation, false), std::memory_order_seq_cst);
        (void)sync_runner_subs();
    }
    return KILN_OK;
}
KilnResult KILN_CALL profile(bool on) {
    if (!g_systems_ok) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lock(g_sys_mu);
    if (!g_systems_ok) return KILN_ERR_UNAVAILABLE;
    return set_profile_locked(on);
}
// The profiler's cost is judged at the start of a world's step, on that world's thread.
void guard_step(uint32_t kind) {
    const uint64_t state = g_prof_state.load(std::memory_order_acquire);
    if (!profile_state_active(state)) return;
    LARGE_INTEGER now{};
    QueryPerformanceCounter(&now);
    double ms = 0, seconds = 0;
    const bool stalled = g_prof_cost.paused();
    if (!stalled && !g_prof_cost.step(kind, now.QuadPart, g_qpf, ms, seconds)) return;
    std::lock_guard lock(g_sys_mu);
    if (!g_profile.active || g_profile.generation != profile_state_generation(state)) return;  // stopped or restarted
    (void)set_profile_locked(false);
    char text[200];
    if (stalled)
        std::snprintf(text, sizeof text, "the profiler switched itself off: %zu consecutive calls cost over %.0f ms each",
                      ProfileCostGuard::kMinSamples, ProfileCostGuard::kLimitMs);
    else
        std::snprintf(text, sizeof text, "the profiler switched itself off: it cost about %.1f ms a step over %.0f s "
                      "(its limit is %.0f ms)", ms, seconds, ProfileCostGuard::kLimitMs);
    g_prof_notes.push_back(g_detail.empty() ? std::string(text) : g_detail + "; " + text);
    g_prof_note = &g_prof_notes.back();
    logf(KILN_LOG_WARN, "types: %s; what it measured until then: /systems top", text);
}
void KILN_CALL on_client_side_pre(const KilnTickInfo* info, void*) {
    if (info) guard_step(info->world_kind);
}
void KILN_CALL on_unload(void*) {
    kiln::retire::shut_down();
    g_modules.disarm();
    g_look.wait();  // no look may run in this service's code once it is unloaded
    release_system_hooks(0, true);
    profile(false);
    {
        std::lock_guard lock(g_sys_mu);
        g_system_owners.disabled.clear();
        (void)publish_system_switches();
        if (!g_external_runner && !g_retained_updates) revoke_runner();
    }
}

// ---- events: registered inline types, bounded maps/pages/posters, copied callback data ----
uint64_t event_type(uint32_t hash) {
    for (uint32_t i = 0; i < g_tt.event_count; ++i) {
        const uint64_t t = g_im.q(g_tt.events + 8ull * i);
        if (g_im.d(t + td::hash) == hash && g_by_hash.count(hash) && g_by_hash.at(hash) == t) return t;
    }
    return 0;
}
int event_stream(uint64_t storage, uint32_t hash, uint64_t& stream) {
    uint64_t schema, map, vals, streams, count;
    if (!read_at(g_memory, storage, 0, schema) || !schema || !add_address(schema, uint64_t(g_ev_map), map)) return -2;
    const int slot = event_slot(g_memory, map, hash);
    if (slot < 0) return slot;
    uint16_t idx;
    if (!read_at(g_memory, map, 0x40, vals) || !read_at(g_memory, vals, uint64_t(slot) * 2, idx) ||
        !read_at(g_memory, storage, uint64_t(g_ev_streams), streams) || !streams ||
        !read_at(g_memory, storage, uint64_t(g_ev_streams) + kStreamCount, count) || count > 65536 || idx >= count ||
        !add_address(streams, uint64_t(idx) * kStreamStride, stream)) return -2;
    return idx;
}
KilnResult prepare_event(uintptr_t world, uint32_t hash, uint64_t& storage, uint64_t& type, uint64_t& stream) {
    if (!g_events_ok) return KILN_ERR_UNAVAILABLE;
    if (!world) return KILN_ERR_INVALID_ARGUMENT;
    bool known_world = false, correct_thread = false;
    for (uint32_t kind = 0; kind < KILN_WORLD_KINDS; ++kind) {
        if (world == g_api->world(kind)) {
            known_world = true;
            correct_thread |= g_api->on_world_thread(kind);
        }
    }
    if (!known_world) return KILN_ERR_INVALID_ARGUMENT;
    if (!correct_thread) return KILN_ERR_WRONG_THREAD;
    type = event_type(hash);
    if (!type) return KILN_ERR_NOT_FOUND;
    if (!add_address(world, uint64_t(g_storage), storage)) return KILN_ERR_INVALID_ARGUMENT;
    const int idx = event_stream(storage, hash, stream);
    if (idx == -2) return KILN_ERR_INTERNAL;
    if (idx < 0) return KILN_ERR_NOT_FOUND;
    const uint32_t size = g_im.d(type + td::size);
    uint32_t stride;
    // The stream's element stride is the reflected size (4-byte events are packed at 4), not the size rounded to 8.
    if (!size || size >= 256 || !read_at(g_memory, stream, 0x14, stride) || stride != size)
        return KILN_ERR_INVALID_ARGUMENT;
    return KILN_OK;
}
KilnResult KILN_CALL event_each(uintptr_t world, uint32_t hash, KilnEventFn fn, void* user) {
    if (!fn) return KILN_ERR_INVALID_ARGUMENT;
    uint64_t storage, type, stream;
    const KilnResult result = prepare_event(world, hash, storage, type, stream);
    if (result != KILN_OK) return result;
    const uint32_t size = g_im.d(type + td::size);
    std::vector<std::vector<uint8_t>> copies;
    if (!copy_events(g_memory, stream, size, copies)) return KILN_ERR_INTERNAL;
    for (const auto& copy : copies) fn(copy.data(), size, user);
    return KILN_OK;
}
// Both callers supply their own snapshot. The journal and the poster must see the same bytes.
KilnResult event_post(uintptr_t world, uint32_t hash, const uint8_t* payload, uint32_t size) {
    if (!payload || !size || size >= 256) return KILN_ERR_INVALID_ARGUMENT;
    uint64_t storage, type, stream;
    const KilnResult result = prepare_event(world, hash, storage, type, stream);
    if (result != KILN_OK) return result;
    if (size != g_im.d(type + td::size) || !valid_payload(g_im, type, payload, size)) return KILN_ERR_INVALID_ARGUMENT;
    uint64_t poster;
    if (!read_at(g_memory, storage, uint64_t(g_ev_streams) + kPosters, poster)) return KILN_ERR_INTERNAL;
    switch (append_event(g_memory, stream, poster, hash, payload, size)) {
        case 0: return KILN_OK;
        case 1: return KILN_ERR_INVALID_ARGUMENT;
        case 2: return KILN_ERR_BUFFER_TOO_SMALL;
        default: return KILN_ERR_INTERNAL;
    }
}

uint32_t KILN_CALL external_runner() { return g_external_state.load(std::memory_order_acquire); }

// ---- ecs_registry: the component catalog as copied records. The game's type table is found once at boot, before
// this table is published, and never replaced for the process, so the catalog cannot change under a read. The
// stamp (component count, type count) is therefore an identity of this process's catalog, not a content hash: it
// would not tell two different catalogs of the same counts apart, and does not need to. Tracking bits are not in
// the type table, so TRACKING_KNOWN stays clear (kiln.types does not guess them from another table). ----
namespace ecs_registry_src {
uint32_t count(void*) { return g_tt.component_count; }
uint64_t stamp(void*) { return static_cast<uint64_t>(g_tt.component_count) << 32 | g_tt.count; }
bool row(void*, uint32_t i, KilnEcsRegistryRow* out) {
    const KilnType* type = component_type_at(i);
    if (!type) return false;
    KilnTypeInfo info{}; info.size = sizeof info;
    if (type_info(type, &info) != KILN_OK) return false;
    *out = KilnEcsRegistryRow{};
    out->size = sizeof *out;
    out->index = i;
    out->component = info.hash;
    out->type_size = info.type_size;
    out->type_identity = info.index;
    return true;
}
} // namespace ecs_registry_src
KilnResult KILN_CALL ecs_registry(uint32_t world_kind, KilnEcsRegistryInfo* info, KilnEcsRegistryRow* rows,
                                  uint32_t capacity, uint32_t* required) {
    // The arguments first, as build() checks them: a bad call is an argument error on every build.
    if (world_kind >= KILN_WORLD_KINDS || !info || info->size < sizeof(KilnEcsRegistryInfo) || (capacity && !rows)) {
        if (required) *required = 0;
        return KILN_ERR_INVALID_ARGUMENT;
    }
    if (!g_tt.component_count) {
        const uint32_t size = info->size;
        *info = KilnEcsRegistryInfo{}; info->size = size; info->status = KILN_ECS_UNAVAILABLE;
        if (required) *required = 0;
        return KILN_ERR_UNAVAILABLE;
    }
    const ktypes::ecs::Source src{nullptr, &ecs_registry_src::count, &ecs_registry_src::stamp, &ecs_registry_src::row};
    return ktypes::ecs::build(src, world_kind, info, rows, capacity, required);
}

// ---- the Gate (lane G10): switching a game system and posting an ECS event are actions of the "ecs" kind ----
// ecs[world].systemEnabled {system, enabled}: system_set_enabled for the asking mod (a switch stays while any owner asks);
// ecs[world].postEvent {hash, bytes}: event_post into the server world. A Gate action runs at the turn; the members run at
// once as before and are recorded as noted calls of their owner (event_post: kiln.types' own; event_post_by: the caller).
enum : uint32_t { kEcsSystemEnabled = 0, kEcsPostEvent, kEcsFields };
const KilnGateActionArg kSystemArgs[] = {
    {{"system", 6}, KILN_GATE_ARG_STRING, KILN_GATE_ARG_REQUIRED, 1, 0, {nullptr, 0}, {"the game system's name (kiln.types system_find)", 47}},
    {{"enabled", 7}, KILN_GATE_ARG_BOOL, KILN_GATE_ARG_REQUIRED, 1, 0, {nullptr, 0}, {"false: this mod asks it off; true: releases the ask", 51}},
};
const KilnGateActionArg kPostArgs[] = {
    {{"hash", 4}, KILN_GATE_ARG_INT, KILN_GATE_ARG_REQUIRED, 0, 4294967295.0, {nullptr, 0}, {"the event type's hash", 21}},
    {{"bytes", 5}, KILN_GATE_ARG_STRING, KILN_GATE_ARG_REQUIRED, 1, 0, {nullptr, 0}, {"the event's bytes as hex (the registered size)", 46}},
};
const KilnGateActionDesc kEcsActions[] = {
    {sizeof(KilnGateActionDesc), kEcsSystemEnabled, {"systemEnabled", 13},
     {"Asks a game system off (or releases the ask): only the systems kiln.types allows", 81}, {nullptr, 0}, kSystemArgs, 2, 0},
    {sizeof(KilnGateActionDesc), kEcsPostEvent, {"postEvent", 9},
     {"Posts one ECS event into the server world (handled at the start of the next step)", 82}, {nullptr, 0}, kPostArgs, 2, 0},
};
KilnGateFieldDesc ecs_field(const char* name) {
    KilnGateFieldDesc d{};
    d.name = KilnStr{name, std::strlen(name)};
    d.type = KILN_REGISTRY_TYPE_INT;
    d.applies = KILN_REGISTRY_APPLIES_NOW;
    d.flags = KILN_GATE_F_ACTION;
    d.save = KILN_GATE_SAVE_SESSION;
    d.min = 1, d.max = 0;
    return d;
}
const KilnGateFieldDesc kEcsFieldDescs[] = {ecs_field("systemEnabled"), ecs_field("postEvent")};
kiln::gate::actions::Table g_ecs_actions{kEcsActions, kEcsFields};
KilnGateKindDesc g_ecs_kind{};
const KilnGateKey kWorldKey{sizeof(KilnGateKey), KILN_GATE_KEY_WORLD, 0, 0};

std::string hex_of(const void* data, uint32_t size) {
    static const char* d = "0123456789abcdef";
    std::string h;
    const auto* p = static_cast<const uint8_t*>(data);
    for (uint32_t i = 0; i < size && i < 255; ++i) h += d[p[i] >> 4], h += d[p[i] & 15];
    return h;
}

KilnResult KILN_CALL system_set_enabled_noted(KilnOwner owner, uint32_t i, bool enabled) {
    const KilnResult rc = system_set_enabled(owner, i, enabled);
    if (owner && i < g_sys.size()) {
        nlohmann::json a{{"system", std::string(g_sys[i].name)}, {"enabled", enabled}};
        g_ecs_actions.noted(owner, kEcsSystemEnabled, kWorldKey, 0, a.dump(), {}, "Types.SetSystemEnabled",
                            rc == KILN_OK ? KILN_GATE_APPLIED : KILN_GATE_REFUSED,
                            rc == KILN_OK ? std::string_view() : std::string_view("gate:refused: kiln.types refused the switch"));
    }
    return rc;
}
KilnResult KILN_CALL event_post_by(KilnOwner owner, uintptr_t world, uint32_t hash, const void* data, uint32_t size) {
    uint8_t payload[255];
    if (!size || size > sizeof payload || !g_memory.read(reinterpret_cast<uintptr_t>(data), payload, size))
        return KILN_ERR_INVALID_ARGUMENT;
    const KilnResult rc = event_post(world, hash, payload, size);
    {
        nlohmann::json a{{"hash", hash}, {"bytes", hex_of(payload, size)}};
        g_ecs_actions.noted(owner ? owner : g_owner, kEcsPostEvent, kWorldKey, 0, a.dump(), {}, "Types.PostEvent",
                            rc == KILN_OK ? KILN_GATE_APPLIED : KILN_GATE_REFUSED,
                            rc == KILN_OK ? std::string_view() : std::string_view("gate:refused: kiln.types refused the event"));
    }
    return rc;
}
KilnResult KILN_CALL event_post_old(uintptr_t world, uint32_t hash, const void* data, uint32_t size) {
    return event_post_by(0, world, hash, data, size);
}

void run_system(void*, kiln::gate::actions::Call& c) {
    const std::string name = c.args.text("system");
    int32_t i = system_find(KilnStr{name.data(), name.size()});
    if (i < 0) return c.refuse("gate:no_key: systemEnabled: no game system \"" + name + "\"");
    const KilnResult rc = system_set_enabled(c.w.owner, static_cast<uint32_t>(i), c.args.flag("enabled"));
    if (rc != KILN_OK) c.refuse("gate:refused: systemEnabled: kiln.types refused it (rc " + std::to_string(rc) + ")");
}
void run_post(void*, kiln::gate::actions::Call& c) {
    const std::string hex = c.args.text("bytes");
    if (hex.size() % 2 || hex.size() > 510) return c.refuse("gate:range: postEvent: \"bytes\" is hex of at most 255 bytes");
    uint8_t bytes[255];
    for (size_t i = 0; i < hex.size(); i += 2) {
        auto v = [](char ch) { return ch >= '0' && ch <= '9' ? ch - '0' : ch >= 'a' && ch <= 'f' ? ch - 'a' + 10 : ch >= 'A' && ch <= 'F' ? ch - 'A' + 10 : -1; };
        const int hi = v(hex[i]), lo = v(hex[i + 1]);
        if (hi < 0 || lo < 0) return c.refuse("gate:range: postEvent: \"bytes\" is hex");
        bytes[i / 2] = static_cast<uint8_t>(hi * 16 + lo);
    }
    const KilnResult rc = event_post(g_api->world(KILN_WORLD_SERVER), static_cast<uint32_t>(c.args.integer("hash")), bytes,
                                     static_cast<uint32_t>(hex.size() / 2));
    if (rc != KILN_OK) c.refuse("gate:refused: postEvent: kiln.types refused it (rc " + std::to_string(rc) + ")");
}
KilnResult KILN_CALL ecs_action(void*, const KilnGateKey* k, const KilnGateBindWrite* w, KilnGateResult* out) {
    return g_ecs_actions.dispatch(k, w, out);
}
void gate_ready() {
    const auto* gi = static_cast<const KilnGateInternalApi*>(
        g_api->service(KilnStr{KILN_GATE_INTERNAL_SERVICE, sizeof KILN_GATE_INTERNAL_SERVICE - 1}, KILN_GATE_INTERNAL_VERSION));
    const auto* ga = static_cast<const KilnGateActionsInternalApi*>(g_api->service(
        KilnStr{KILN_GATE_ACTIONS_INTERNAL_SERVICE, sizeof KILN_GATE_ACTIONS_INTERNAL_SERVICE - 1}, KILN_GATE_ACTIONS_INTERNAL_VERSION));
    if (!gi || gi->kind_desc_size != sizeof(KilnGateKindDesc) || gi->bind_write_size != sizeof(KilnGateBindWrite)) return;
    g_ecs_kind.size = sizeof g_ecs_kind;
    g_ecs_kind.space = KILN_GATE_SPACE_INST;
    g_ecs_kind.registry = KilnStr{"ecs", 3};
    g_ecs_kind.fields = kEcsFieldDescs;
    g_ecs_kind.field_count = kEcsFields;
    g_ecs_kind.key_kind = KILN_GATE_KEY_WORLD;
    g_ecs_kind.world_kind = KILN_WORLD_SERVER;
    g_ecs_kind.side = KILN_SIDE_SERVER;
    g_ecs_kind.flags = KILN_GATE_KIND_NO_SAVE;
    g_ecs_kind.resolve_key = [](void*, KilnStr t, KilnGateKey* out) -> KilnResult {
        if (std::string(t.ptr ? t.ptr : "", t.len) != "world") return KILN_ERR_NOT_FOUND;
        *out = kWorldKey;
        return KILN_OK;
    };
    g_ecs_kind.key_alive = [](void*, const KilnGateKey*) -> int32_t { return 1; };
    g_ecs_kind.read = [](void*, const KilnGateKey*, uint32_t, KilnContentValue*) -> KilnResult { return KILN_ERR_UNAVAILABLE; };
    g_ecs_kind.action = &ecs_action;
    g_ecs_actions.on(kEcsSystemEnabled, &run_system, nullptr);
    g_ecs_actions.on(kEcsPostEvent, &run_post, nullptr);
    uint32_t kind = 0, first = 0;
    if (gi->register_kind(g_owner, &g_ecs_kind, &kind, &first) != KILN_OK) return;
    g_ecs_actions.attach(ga, g_owner, g_ecs_kind, first);
    logf(KILN_LOG_INFO, "types: system switches and event posts are actions of the Gate (ecs[world].systemEnabled, postEvent)");
}

const KilnTypesApi kTable = {
    {sizeof(KilnTypesApi), KILN_TYPES_VERSION}, &status, &type_count, &type_at, &type_by_hash, &type_by_name, &type_info,
    &type_field, &type_enum, &component_type_count, &component_type_at, &event_type_count, &event_type_at,
    &system_count, &system_info, &system_find, &system_set_enabled_noted, &profile, &event_each, &event_post_old, &system_release_owner, &system_hook, &system_unhook,
    &external_runner,
    &type_impact_name,
    &in_system_callback,
    &ecs_registry,
    &event_post_by,
};

// After every service's kiln_plugin_main: kiln.world (it loads after kiln.types) and its wrap_original.
void KILN_CALL on_ready(void*) {
    gate_ready();
    const auto* w = static_cast<const KilnWorldApi*>(g_api->service(KilnStr{KILN_WORLD_SERVICE, sizeof(KILN_WORLD_SERVICE) - 1}, 4));
    if (w && w->header.size >= offsetof(KilnWorldApi, wrap_original) + sizeof(void*) && w->wrap_original)
        g_wrap_original.store(w->wrap_original, std::memory_order_release);
}

bool cst(const char* n, int64_t* out) { return g_api->constant(KilnStr{n, std::strlen(n)}, out) == KILN_OK; }
bool feat(const char* n) { return g_api->feature(KilnStr{n, std::strlen(n)}); }

void add_detail(const std::string& s) { g_detail += (g_detail.empty() ? "" : "; ") + s; }

// types.impact_names to kiln.caps (in the core, there before any service DLL loads). An older core has no kiln.caps:
// then the row is missing and Kiln.Api answers the capability off.
void report_impact_row() {
    auto* caps = static_cast<const KilnCapsApi*>(g_api->service(KilnStr{KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1}, KILN_CAPS_VERSION));
    if (!caps || caps->header.size < offsetof(KilnCapsApi, report) + sizeof(void*) || !caps->report) return;
    std::string text;
    if (g_impact.ok)
        text = std::to_string(g_impact.valid) + " types, " + std::to_string(g_impact.distinct) + " distinct Impact names, " +
               std::to_string(g_impact.shared) + " shared by several types";
    else
        text = g_impact.why;
    const KilnResult rc = caps->report(g_owner, KilnStr{kImpactCap, std::strlen(kImpactCap)},
                                       g_impact.ok ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
                                       g_impact.ok ? KILN_CAP_REASON_NONE : KILN_CAP_REASON_SYMBOL_MISSING, ks(text));
    if (rc != KILN_OK) logf(KILN_LOG_WARN, "types: kiln.caps refused the row %s (%d)", kImpactCap, rc);
}

}  // namespace

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* api, KilnOwner owner, KilnPluginInfo* info) {
    if (!api || !info || api->abi_version != KILN_ABI_VERSION || api->size < sizeof(KilnApi)) return KILN_ERR_UNAVAILABLE;
    g_api = api;
    g_owner = owner;
    kiln::retire::attach(api, owner, &owner_retiring);
    gf::bind_from(api);
    info->on_unload = &on_unload;
    if (info->size >= offsetof(KilnPluginInfo, on_ready) + sizeof(info->on_ready)) info->on_ready = &on_ready;
    info->id = KilnStr{KILN_TYPES_SERVICE, sizeof(KILN_TYPES_SERVICE) - 1};
    info->version = KilnStr{"1", 1};
    LARGE_INTEGER f;
    QueryPerformanceFrequency(&f);
    g_qpf = f.QuadPart ? f.QuadPart : 1;
    const auto t0 = std::chrono::steady_clock::now();
    if (!image_of_process(g_im)) {
        logf(KILN_LOG_ERROR, "types: the exe has no .text/.rdata: unavailable");
        return KILN_ERR_UNAVAILABLE;
    }
    g_tt = find_type_table(g_im);
    if (!g_tt.error.empty()) {
        add_detail("type table: " + g_tt.error);
        g_tt = TypeTable{.error = g_tt.error};
    } else {
        index_types();
    }
    g_impact = index_impact_names(g_im, g_tt);
    if (!g_impact.ok && g_tt.error.empty()) add_detail(g_impact.why);
    if (!g_tt.component_count) add_detail("the ECS component/event lists were not found");
    g_sys = scan_systems(g_im);
    const size_t n = g_sys.size();
    g_off = std::make_unique<std::atomic<bool>[]>(n);
    g_calls = std::make_unique<std::atomic<uint64_t>[]>(n);
    g_ticks = std::make_unique<std::atomic<uint64_t>[]>(n);
    g_kinds = std::make_unique<std::atomic<uint8_t>[]>(n);
    for (size_t i = 0; i < n; ++i) g_sys_by_fn.emplace_back(g_sys[i].fn, static_cast<uint32_t>(i));
    std::sort(g_sys_by_fn.begin(), g_sys_by_fn.end());
    g_modules.arm();  // before the startup check, so a DLL loading in between is re-checked
    const std::string conflict = g_conflicts.startup();
    if (!conflict.empty()) add_detail("system runner disabled: " + conflict);
    // SET seen at start (or modules that could not be read): the runner is never installed, and wraps stay off
    if (!conflict.empty()) g_external_state.store(g_conflicts.cannot_tell() ? 2u : 1u, std::memory_order_release);
    const uintptr_t runner = gf::types::programRunner::address();
    if (conflict.empty() && n && feat("types.systems") && runner && g_im.text.has(runner, 40)) {
        // Prove and park the physical hook at boot (subscribe once, then unsubscribe immediately) so
        // types.programRunner is hooked with live_subs == 0 while idle (no runtime CHECKED risk later,
        // and entry_trampoline returns immediately when nothing is disabled or profiling).
        auto sub_after = gf::types::programRunner::after<&runner_after>(g_owner, 0, 0, "types/ProgramRunner");
        auto sub_before =
            sub_after ? gf::types::programRunner::before<&runner_before>(g_owner, 0, 0, "types/ProgramRunner")
                      : gf::Subscription{};
        if (sub_after && sub_before) {
            sub_before.reset();
            sub_after.reset();
            g_systems_ok = true;
        } else {
            sub_before.reset();
            sub_after.reset();
            add_detail("hooking the program runner failed");
        }
    } else {
        add_detail(n ? "the program runner was not found (sigdb types.systems)" : "no system descriptors found");
    }
    if (g_systems_ok) {
        KilnHandle tick = 0, world = 0;
        if (g_api->subscribe_tick(g_owner, KILN_TICK_PRE, &on_pre, nullptr, &tick) != KILN_OK ||
            g_api->subscribe_world(g_owner, &on_world, nullptr, &world) != KILN_OK) {
            if (tick) g_api->unsubscribe(tick);
            if (world) g_api->unsubscribe(world);
            revoke_runner();
            g_systems_ok = false;
            add_detail("system owner/world cleanup unavailable");
        }
    }
    // The client's own two worlds step on the game's main thread, also on a player who joined a server: without their
    // steps the profiler's cost there is not judged (never a reason to switch it off).
    if (g_systems_ok && g_api->side() == KILN_SIDE_CLIENT)
        for (const uint32_t kind : {uint32_t(KILN_WORLD_PREDICTION), uint32_t(KILN_WORLD_CLIENT)}) {
            KilnHandle h = 0;
            if (g_api->subscribe_world_tick(g_owner, kind, KILN_TICK_PRE, &on_client_side_pre, nullptr, &h) != KILN_OK)
                logf(KILN_LOG_WARN, "types: no steps of world %u: the profiler's cost there is not judged", kind);
        }
    // The streams and the map pointer live in the world's ECS storage (world + world.storage, a core constant); the
    // event map is in the registry that storage points to.
    g_events_ok = feat("types.events") && cst("types/events.map", &g_ev_map) && cst("types/events.streams", &g_ev_streams) &&
                  cst("world.storage", &g_storage);
    g_events_ok = g_events_ok && g_tt.error.empty() && g_tt.event_count && g_ev_map >= 0 && g_ev_map < 0x1000000 &&
                  g_ev_streams >= 0 && g_ev_streams < 0x1000000 && g_storage >= 0 && g_storage < 0x1000000;
    if (g_events_ok) g_ev_streams += 0x28;  // the capture is the lea's displacement; the streams start 0x28 later
    else add_detail("event streams not found (sigdb types.events)");
    const double ms = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
    logf(g_detail.empty() ? KILN_LOG_INFO : KILN_LOG_WARN,
         "types: %u types (%u components, %u events), %zu systems%s, events %s, impact names %s; %.1f ms%s%s", g_tt.count,
         g_tt.component_count, g_tt.event_count, n, g_systems_ok ? " (runner hooked)" : " (switching off)",
         g_events_ok ? "on" : "off", g_impact.ok ? "on" : "off", ms, g_detail.empty() ? "" : "; ", g_detail.c_str());
    if (g_impact.ok)
        logf(KILN_LOG_INFO, "types: impact names: %u of %u types (%u distinct, %u shared by several types, %u empty, %u malformed)",
             g_impact.valid, g_tt.count, g_impact.distinct, g_impact.shared, g_impact.empty, g_impact.malformed);
    const KilnResult registered = api->register_service(owner, KilnStr{KILN_TYPES_SERVICE, sizeof(KILN_TYPES_SERVICE) - 1}, &kTable);
    if (registered == KILN_OK) report_impact_row();
    return registered;
}
