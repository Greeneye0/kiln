// SPDX-License-Identifier: MIT
// gate: binder worldState (kiln.rules.base_count: named Flame Altars taken back off the game's own per-step altar count, within the room under its base structures)
// gate: raw-function resolves non-function ECS program anchors rules/BaseCount, rules/BaseCountReset and call-target anchor rules/BaseLimitFn
// kiln.rules.base_count (native/core/abi/services/kiln_base_count.h): Flame Altars left out of the game's own altar
// count, for altar classes (managed Kiln.Rules, AltarClass.Uncounted). The game's side: docs/re/build.md section 14.
//
// The game counts again in every server step: home_base_count_reset zeroes ServerProgressSystem's count, then
// home_base_count adds one per BaseIdComponent entity whose abandoned byte is 0 (sigdb rules/BaseCount, the add and the
// test pinned with their offsets). Kiln wraps home_base_count (kiln.world, made at the first non-empty set):
//   Before, at the step's first slice: the count must read 0 (it was reset in this step; else the step is left alone),
//     and the room is taken: hard - the game's altar limit at the world's Flame level (sigdb limits/AltarLimit, called as
//     the game's checks call it: BalancingRegistry and ServerProgressSystem's level), hard = the reservation slots the
//     placement check walks (rules/basecount.slots, 16).
//   After, per slice: each named altar the game counted (not abandoned) comes back off the count while the step's room
//     lasts. The placement check compares limit with count + reservations, so the world's altars plus pending
//     placements never pass `hard`.
// The room is the step's, but the limit can rise before the next recount: the Flame level (program server_progress
// copies it into ServerProgressSystem, in any order with the checks) or a mod's altar limit (set on the tick thread).
// A check that saw the old room with the new limit could let the world pass `hard`. So right after server_progress
// (a stage on it, the only program that writes the level) and at every tick's Pre and Post, the altars past the new
// room count again at once (recount_past_room). Lowering waits until that stage is active and stops with it.
// Stages run on the world's thread or the game's workers: atomics only. The named set is a seqlock the tick thread writes.
#include "base_count.h"

#include <windows.h>

#include <atomic>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <string>
#include <string_view>
#include <initializer_list>

#include "game_functions/limits.g.h"
#include "services/kiln_base_count.h"
#include "services/kiln_world.h"

namespace kiln_rules_base_count {
namespace {

namespace gf = kiln::gate::functions;
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnWorldApi* W = nullptr;

KilnStr ks(const char* s) { return KilnStr{s, std::strlen(s)}; }

void logf(int32_t level, const char* fmt, ...) {
    char buf[512];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (g_api && g_api->log) g_api->log(g_owner, level, ks(buf));
}

// ---- the build's names (resolve, once) ----
struct Layout {
    uintptr_t base_count = 0, reset = 0;  // absolute: home_base_count's and the reset's updates
    int64_t abandoned = 0, count = 0, highest = 0, level = 0, hard = 0;
};
Layout L;
std::string g_off;  // non-empty: rules.base_count cannot work in this process (resolve() or ready() said why)
bool g_ready = false;  // ready() has checked kiln.world and subscribed (or logged OFF)

bool sym(const char* name, uintptr_t* out) { return g_api->symbol(ks(name), out) == KILN_OK && *out; }
bool cst(const char* name, int64_t* out, int64_t lo, int64_t hi) {
    return g_api->constant(ks(name), out) == KILN_OK && *out >= lo && *out <= hi;
}

std::string resolve() {
    if (!g_api->feature(ks("rules.base_count"))) return "sigdb feature rules.base_count is off on this game build";
    uintptr_t fn = 0;
    const uintptr_t limit = gf::limits::altarLimit::address();
    if (!sym("rules/BaseCount", &L.base_count) || !sym("rules/BaseCountReset", &L.reset) || !sym("rules/BaseLimitFn", &fn) ||
        !limit)
        return "the game's altar count or limit was not found on this game build";
    if (fn != limit) return "the game's altar checks call another function than limits/AltarLimit";
    if (!cst("rules/basecount.abandoned", &L.abandoned, 0, 0xff) || !cst("rules/basecount.count", &L.count, 0, 0xfc) ||
        !cst("rules/basecount.highest", &L.highest, 0, 0xfc) || !cst("rules/basecount.level", &L.level, 0, 0xfc) ||
        !cst("rules/basecount.slots", &L.hard, 1, 255) || (L.count & 3) || (L.level & 3) || L.count == L.highest ||
        L.count == L.level)
        return "the game's altar count has another layout on this game build";
    return "";
}

// ---- the named set (tick thread writes; stages read) ----
std::atomic<uint32_t> g_seq{0}, g_named{0};
std::atomic<uint32_t> g_ids[KILN_BASE_COUNT_MAX];

struct Named {
    uint32_t n = 0;
    uint32_t ids[KILN_BASE_COUNT_MAX];
    bool has(uint32_t id) const {
        for (uint32_t i = 0; i < n; ++i)
            if (ids[i] == id) return true;
        return false;
    }
};
bool snapshot(Named* out) {
    for (int tries = 0; tries < 4; ++tries) {
        const uint32_t s0 = g_seq.load(std::memory_order_acquire);
        if (s0 & 1) continue;
        out->n = g_named.load(std::memory_order_relaxed);
        if (out->n > KILN_BASE_COUNT_MAX) return false;
        for (uint32_t i = 0; i < out->n; ++i) out->ids[i] = g_ids[i].load(std::memory_order_relaxed);
        std::atomic_thread_fence(std::memory_order_acquire);
        if (g_seq.load(std::memory_order_relaxed) == s0) return true;
    }
    return false;  // the tick thread writes now: this slice is left alone
}
void publish_named(const KilnEntity* ids, uint32_t n) {
    g_seq.fetch_add(1, std::memory_order_acq_rel);  // odd: writing
    for (uint32_t i = 0; i < n; ++i) g_ids[i].store(ids[i], std::memory_order_relaxed);
    g_named.store(n, std::memory_order_relaxed);
    g_seq.fetch_add(1, std::memory_order_release);  // even: done
}

// ---- the program (install) ----
int32_t g_index = -1;                           // home_base_count in the server directory when wrapped
int32_t w_base = -1, w_bal = -1, w_sps = -1;    // TPL BaseIdComponent, SYS_READ BalancingRegistry, SYS_WRITE ServerProgressSystem
int32_t p_sps = -1;                             // server_progress's SYS_WRITE ServerProgressSystem
KilnHandle g_before = 0, g_after = 0, g_progress = 0;
std::atomic<uint32_t> g_guarded{0};             // 1: the stage on server_progress is active (the tick thread looks, each Pre)
bool g_want = false;                            // a non-empty set came: make the wraps
std::string g_detail;                           // why the wraps are not made / stopped

bool name_is(KilnStr s, std::string_view want) {
    const std::string_view v(s.ptr, s.len);
    if (v == want) return true;
    return v.size() > want.size() + 2 && v.substr(v.size() - want.size()) == want && v.substr(v.size() - want.size() - 2, 2) == "::";
}
int32_t list_index(int32_t index, int32_t list, std::string_view name) {
    KilnStr names[64]{};
    const int32_t n = W->game_program_list(KILN_WORLD_SERVER, index, list, names, 64);
    for (int32_t i = 0; i < n && i < 64; ++i)
        if (name_is(names[i], name)) return i;
    return -1;
}
bool wraps_api() {
    return W && W->header.size >= offsetof(KilnWorldApi, game_slice_slot) + sizeof(void*) && W->game_program_find &&
           W->game_program_info && W->game_program_list && W->game_program_wrap && W->game_program_unwrap && W->game_wrap_info &&
           W->game_slice_iterate && W->game_slice_slot;
}
uintptr_t image_base() { return reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr)); }

// The program at `name` runs the update `want` (absolute); its index, or -1 with *why (*final: it will not change).
int32_t program(const char* name, uintptr_t want, std::string* why, bool* final) {
    const int32_t index = W->game_program_find(KILN_WORLD_SERVER, ks(name));
    if (index < 0) return *why = std::string("the server world's programs have no ") + name + " (yet)", -1;
    KilnGameProgramInfo info{};
    info.size = sizeof info;
    if (W->game_program_info(KILN_WORLD_SERVER, index, &info) != KILN_OK) return *why = std::string(name) + "'s entry did not read", -1;
    *final = true;
    if (info.flags & (KILN_GAME_PROGRAM_NO_UPDATE | KILN_GAME_PROGRAM_NO_VIEW))
        return *why = std::string(name) + " has no update or no slot view in the server world", -1;
    if (!info.update_rva || info.update_rva + image_base() != want)
        return *why = std::string(name) + " runs other code than the game's count on this build", -1;
    *final = false;
    return index;
}

void KILN_CALL before(KilnGameSlice* slice, void*);
void KILN_CALL after(KilnGameSlice* slice, void*);
void KILN_CALL progress_after(KilnGameSlice* slice, void*);

// Tick thread: makes the two stages once the server world's directory is read. false: not yet (g_detail says why).
bool install() {
    if (g_before || g_after) return true;
    if (!wraps_api()) return g_detail = "kiln.world has no program wraps here", false;
    std::string why;
    bool final = false;
    const int32_t reset = program("home_base_count_reset", L.reset, &why, &final);
    const int32_t index = reset < 0 ? -1 : program("home_base_count", L.base_count, &why, &final);
    if (index < 0) {
        if (final) g_off = why;  // for the process: this build's programs do not change
        return g_detail = why, false;
    }
    w_base = list_index(index, KILN_GAME_LIST_TPL, "BaseIdComponent");
    w_bal = list_index(index, KILN_GAME_LIST_SYS_READ, "BalancingRegistry");
    w_sps = list_index(index, KILN_GAME_LIST_SYS_WRITE, "ServerProgressSystem");
    if (w_base < 0 || w_bal < 0 || w_sps < 0)
        return g_off = g_detail = "home_base_count does not name BaseIdComponent, BalancingRegistry and ServerProgressSystem", false;
    // server_progress writes the Flame level the limit reads: the guard against a rise before the next recount
    const int32_t sp = W->game_program_find(KILN_WORLD_SERVER, ks("server_progress"));
    if (sp < 0) return g_detail = "the server world's programs have no server_progress (yet)", false;
    KilnGameProgramInfo spi{};
    spi.size = sizeof spi;
    if (W->game_program_info(KILN_WORLD_SERVER, sp, &spi) != KILN_OK) return g_detail = "server_progress's entry did not read", false;
    p_sps = list_index(sp, KILN_GAME_LIST_SYS_WRITE, "ServerProgressSystem");
    if ((spi.flags & (KILN_GAME_PROGRAM_NO_UPDATE | KILN_GAME_PROGRAM_NO_VIEW)) || p_sps < 0 ||
        list_index(sp, KILN_GAME_LIST_READ, "Level") < 0)
        return g_off = g_detail = "server_progress does not write ServerProgressSystem from Level with a slot view", false;
    g_index = index;
    KilnResult rc = W->game_program_wrap(g_owner, KILN_WORLD_SERVER, sp, KILN_WRAP_AFTER, 0, &progress_after, nullptr, &g_progress);
    if (rc == KILN_OK) rc = W->game_program_wrap(g_owner, KILN_WORLD_SERVER, index, KILN_WRAP_BEFORE, 0, &before, nullptr, &g_before);
    if (rc == KILN_OK) rc = W->game_program_wrap(g_owner, KILN_WORLD_SERVER, index, KILN_WRAP_AFTER, 0, &after, nullptr, &g_after);
    if (rc != KILN_OK || !g_before || !g_after || !g_progress) {
        if (g_progress) W->game_program_unwrap(g_progress);
        if (g_before) W->game_program_unwrap(g_before);
        if (g_after) W->game_program_unwrap(g_after);
        g_before = g_after = g_progress = 0;
        g_detail = rc == KILN_ERR_UNAVAILABLE ? "kiln.world's wraps are off (native SET is loaded, or wraps do not work here)"
                                              : "kiln.world refused the stages on home_base_count (" + std::to_string(rc) + ")";
        g_off = g_detail;  // for the process: a refusal does not change
        return false;
    }
    g_detail.clear();
    logf(KILN_LOG_INFO, "base count: stages on home_base_count made (count +0x%llx, abandoned +0x%llx, level +0x%llx, %lld base "
         "structures); they apply in the server world's next Pre", static_cast<unsigned long long>(L.count),
         static_cast<unsigned long long>(L.abandoned), static_cast<unsigned long long>(L.level), static_cast<long long>(L.hard));
    return true;
}

// The state of a wrap: KILN_BASE_COUNT_PENDING / _ACTIVE / _STOPPED (with *why).
uint32_t wrap_state(KilnHandle h, std::string* why) {
    KilnGameWrapInfo info{};
    info.size = sizeof info;
    if (W->game_wrap_info(h, &info) != KILN_OK) return *why = "kiln.world no longer knows the stage", KILN_BASE_COUNT_STOPPED;
    info.detail[sizeof info.detail - 1] = 0;
    if (info.state == KILN_WRAP_PENDING) return KILN_BASE_COUNT_PENDING;
    if (info.state == KILN_WRAP_ACTIVE && info.disabled == KILN_WRAP_OK) return KILN_BASE_COUNT_ACTIVE;
    *why = std::string("kiln.world stopped the stage") + (info.detail[0] ? ": " : "") + info.detail;
    return KILN_BASE_COUNT_STOPPED;
}

// ---- the step (stages) ----
std::atomic<uint64_t> g_step{~0ull};
std::atomic<uint32_t> g_step_ok{0}, g_step_room{0}, g_step_left{0};
std::atomic<int32_t> g_step_after{-1};  // the count after the step's latest slice
std::atomic<int32_t> g_last_counted{-1}, g_last_left{0};
std::atomic<uint64_t> g_steps{0}, g_skipped{0};
std::atomic<uint32_t> g_broken{0};  // 1: a stage found no slot view, 2: a slot too small for the offsets
std::atomic<void*> g_bal{nullptr};  // the BalancingRegistry home_base_count's view gave (the world's)
std::atomic<uint64_t> g_recounted{0};

uint32_t room_of(int64_t limit, int64_t hard) { return limit < 0 || hard <= 0 || limit >= hard ? 0u : static_cast<uint32_t>(hard - limit); }

// The game's altar limit, as its checks get it (BalancingRegistry, the world's Flame level); -1 on a fault.
int64_t call_limit(void* balancing, uint32_t level) {
    const auto res = gf::limits::altarLimit::call(g_owner, balancing, level);
    return res.ok() ? static_cast<int64_t>(res.value) : -1;
}

// A step's results, at the next step's first Before.
void close_step(uint64_t prev) {
    if (prev == ~0ull) return;
    const uint32_t left = g_step_left.load(std::memory_order_relaxed);
    const int32_t after_count = g_step_after.load(std::memory_order_relaxed);
    if (!g_step_ok.load(std::memory_order_relaxed)) return;
    g_last_counted.store(after_count < 0 ? -1 : after_count + static_cast<int32_t>(left), std::memory_order_relaxed);
    g_last_left.store(static_cast<int32_t>(left), std::memory_order_relaxed);
    if (left) g_steps.fetch_add(1, std::memory_order_relaxed);
}

struct Begin {
    KilnGameSlice* slice;
    bool read = false;
    uint32_t count = 0;
    int64_t limit = -1;
};
uint32_t KILN_CALL begin_each(uint64_t* iter, uint32_t, KilnEntity, void* user) {
    auto& b = *static_cast<Begin*>(user);
    uint32_t n = 0;
    uint8_t writable = 0;
    auto* sps = static_cast<uint8_t*>(W->game_slice_slot(b.slice, iter, KILN_GAME_LIST_SYS_WRITE, w_sps, &n, &writable));
    void* bal = W->game_slice_slot(b.slice, iter, KILN_GAME_LIST_SYS_READ, w_bal, &n, &writable);
    if (!sps || !bal) return 1;
    b.read = true;
    g_bal.store(bal, std::memory_order_relaxed);
    b.count = *reinterpret_cast<const uint32_t*>(sps + L.count);
    b.limit = call_limit(bal, *reinterpret_cast<const uint32_t*>(sps + L.level));
    return 1;  // the singletons are the same for every entity
}

void KILN_CALL before(KilnGameSlice* slice, void*) {
    if (!slice || slice->world_kind != KILN_WORLD_SERVER) return;
    if (!g_named.load(std::memory_order_acquire) || !g_guarded.load(std::memory_order_acquire)) {
        // nothing is left out in this step: the game counts every altar again (no count of Kiln's stands to correct)
        if (g_step_left.load(std::memory_order_relaxed)) g_step_left.store(0, std::memory_order_relaxed);
        return;
    }
    uint64_t prev = g_step.load(std::memory_order_acquire);
    if (prev == slice->step || !g_step.compare_exchange_strong(prev, slice->step, std::memory_order_acq_rel)) return;
    close_step(prev);
    g_step_ok.store(0, std::memory_order_relaxed);
    g_step_left.store(0, std::memory_order_relaxed);
    g_step_after.store(-1, std::memory_order_relaxed);
    Begin b{slice};
    W->game_slice_iterate(slice, &begin_each, &b);
    if (!b.read) {
        if (slice->count) g_broken.store(1, std::memory_order_relaxed);
        return;
    }
    g_step_room.store(room_of(b.limit, L.hard), std::memory_order_relaxed);
    g_step_after.store(static_cast<int32_t>(b.count), std::memory_order_relaxed);
    if (b.count != 0) {
        g_skipped.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    g_step_ok.store(1, std::memory_order_release);
}

struct After {
    KilnGameSlice* slice;
    const Named* named;
    uint32_t* count = nullptr;
};
uint32_t KILN_CALL after_each(uint64_t* iter, uint32_t, KilnEntity entity, void* user) {
    auto& a = *static_cast<After*>(user);
    uint32_t n = 0;
    uint8_t writable = 0;
    if (!a.count) {
        auto* sps = static_cast<uint8_t*>(W->game_slice_slot(a.slice, iter, KILN_GAME_LIST_SYS_WRITE, w_sps, &n, &writable));
        if (!sps) return g_broken.store(1, std::memory_order_relaxed), 1;
        a.count = reinterpret_cast<uint32_t*>(sps + L.count);
    }
    if (!a.named->has(entity)) return 0;
    const auto* base = static_cast<const uint8_t*>(W->game_slice_slot(a.slice, iter, KILN_GAME_LIST_TPL, w_base, &n, &writable));
    if (!base) return g_broken.store(1, std::memory_order_relaxed), 1;
    if (n && n <= static_cast<uint32_t>(L.abandoned)) return g_broken.store(2, std::memory_order_relaxed), 1;
    if (base[L.abandoned] != 0) return 0;  // the game did not count it
    uint32_t left = g_step_left.load(std::memory_order_relaxed);
    do {
        if (left >= g_step_room.load(std::memory_order_relaxed)) return 0;  // no room left under the game's base structures
    } while (!g_step_left.compare_exchange_weak(left, left + 1, std::memory_order_acq_rel));
    std::atomic_ref<uint32_t> count(*a.count);
    uint32_t v = count.load(std::memory_order_relaxed);
    do {
        if (v == 0) {
            g_step_left.fetch_sub(1, std::memory_order_relaxed);
            return 0;
        }
    } while (!count.compare_exchange_weak(v, v - 1, std::memory_order_acq_rel));
    return 0;
}

void KILN_CALL after(KilnGameSlice* slice, void*) {
    if (!g_named.load(std::memory_order_acquire) || !slice || !slice->count) return;
    if (g_step.load(std::memory_order_acquire) != slice->step || !g_step_ok.load(std::memory_order_acquire)) return;
    if (!g_guarded.load(std::memory_order_acquire)) return;
    Named named;
    if (!snapshot(&named)) return;
    After a{slice, &named};
    W->game_slice_iterate(slice, &after_each, &a);
    if (a.count) g_step_after.store(static_cast<int32_t>(std::atomic_ref<uint32_t>(*a.count).load(std::memory_order_relaxed)),
                                    std::memory_order_relaxed);
}

// The count Kiln lowered still stands and the limit rose since: the altars past the room the new limit leaves count again
// at once. sps: ServerProgressSystem; bal: BalancingRegistry (null or a fault: no room). Only where no other writer of
// the count runs: after server_progress (it and home_base_count both write ServerProgressSystem, so they never overlap)
// or on the tick thread between steps. A count that is no longer the one Kiln left (the game counted again) is left alone.
void recount_past_room(uint8_t* sps, void* bal) {
    const uint32_t left = g_step_left.load(std::memory_order_relaxed);
    const int32_t after_count = g_step_after.load(std::memory_order_relaxed);
    if (!left || after_count < 0) return;
    std::atomic_ref<uint32_t> count(*reinterpret_cast<uint32_t*>(sps + L.count));
    uint32_t v = count.load(std::memory_order_relaxed);
    if (v != static_cast<uint32_t>(after_count)) return;
    const int64_t limit = bal ? call_limit(bal, *reinterpret_cast<const uint32_t*>(sps + L.level)) : -1;
    const uint32_t room = room_of(limit, L.hard);
    if (left <= room) return;
    if (!count.compare_exchange_strong(v, v + (left - room), std::memory_order_acq_rel)) return;
    g_step_left.store(room, std::memory_order_relaxed);
    g_step_after.store(static_cast<int32_t>(v + (left - room)), std::memory_order_relaxed);
    g_recounted.fetch_add(1, std::memory_order_relaxed);
}

uint32_t KILN_CALL progress_each(uint64_t* iter, uint32_t, KilnEntity, void* user) {
    uint32_t n = 0;
    uint8_t writable = 0;
    auto* slice = static_cast<KilnGameSlice*>(user);
    if (auto* sps = static_cast<uint8_t*>(W->game_slice_slot(slice, iter, KILN_GAME_LIST_SYS_WRITE, p_sps, &n, &writable)))
        recount_past_room(sps, g_bal.load(std::memory_order_relaxed));
    else
        g_broken.store(1, std::memory_order_relaxed);
    return 1;  // the singleton is the same for every entity
}

// After server_progress (which wrote the Flame level): a rise counts the altars past the new room again.
void KILN_CALL progress_after(KilnGameSlice* slice, void*) {
    if (!slice || slice->world_kind != KILN_WORLD_SERVER || !slice->count || !g_step_left.load(std::memory_order_relaxed)) return;
    W->game_slice_iterate(slice, &progress_each, slice);
}

// ---- the tick thread ----
uintptr_t singleton(uintptr_t world, std::initializer_list<const char*> names) {
    for (const char* n : names)
        if (const uintptr_t p = g_api->singleton(world, ks(n))) return p;
    return 0;
}
bool read_u32(uintptr_t at, uint32_t* out) {
    __try {
        *out = *reinterpret_cast<const uint32_t*>(at);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
    return true;
}
// The game's altar limit now, from the server world's singletons; -1 when they cannot be read.
int64_t limit_now() {
    const uintptr_t world = g_api->server_world();
    if (!world || !g_api->singleton) return -1;
    const uintptr_t sps = singleton(world, {"ServerProgressSystem", "keen::ecs::ServerProgressSystem", "ecs::ServerProgressSystem"});
    const uintptr_t bal = singleton(world, {"BalancingRegistry", "keen::BalancingRegistry"});
    uint32_t level = 0;
    if (!sps || !bal || !read_u32(sps + static_cast<uintptr_t>(L.level), &level)) return -1;
    return call_limit(reinterpret_cast<void*>(bal), level);
}

// Between steps (none of the world's jobs run): a mod's altar limit may have risen.
void recount_now() {
    if (!g_step_left.load(std::memory_order_relaxed)) return;
    const uintptr_t world = g_api->server_world();
    if (!world || !g_api->singleton) return;
    const uintptr_t sps = singleton(world, {"ServerProgressSystem", "keen::ecs::ServerProgressSystem", "ecs::ServerProgressSystem"});
    const uintptr_t bal = singleton(world, {"BalancingRegistry", "keen::BalancingRegistry"});
    if (!sps) return;
    __try {
        recount_past_room(reinterpret_cast<uint8_t*>(sps), reinterpret_cast<void*>(bal));
    } __except (EXCEPTION_EXECUTE_HANDLER) {
    }
}

void KILN_CALL on_pre(const KilnTickInfo*, void*) {
    if (g_want && !g_before && g_off.empty()) install();
    recount_now();
    // lowering only while the guard on server_progress is in its chain and not disabled (kiln.world applies it in a Pre)
    std::string why;
    g_guarded.store(g_progress && wrap_state(g_progress, &why) == KILN_BASE_COUNT_ACTIVE ? 1u : 0u, std::memory_order_release);
}

void KILN_CALL on_post(const KilnTickInfo*, void*) { recount_now(); }

void KILN_CALL on_world(const KilnWorldEvent* e, void*) {
    if (!e || e->kind != KILN_WORLD_SERVER || e->event != KILN_WORLD_STOPPING) return;
    // entity ids of this world mean nothing in the next one: the set goes (Kiln.Rules names the altars again)
    publish_named(nullptr, 0);
    g_step.store(~0ull, std::memory_order_relaxed);
    g_step_left.store(0, std::memory_order_relaxed);
    g_step_after.store(-1, std::memory_order_relaxed);
    g_bal.store(nullptr, std::memory_order_relaxed);
    g_last_counted.store(-1, std::memory_order_relaxed);
    g_last_left.store(0, std::memory_order_relaxed);
}

KilnResult KILN_CALL t_set(const KilnEntity* entities, uint32_t count) {
    if (count > KILN_BASE_COUNT_MAX || (count && !entities)) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!g_ready) kiln_rules_base_count::ready();
    if (!g_off.empty()) return KILN_ERR_UNAVAILABLE;
    publish_named(entities, count);
    if (count && !g_want) {
        g_want = true;
        install();  // or in a later Pre, once the server world's programs are read
        if (!g_off.empty()) {
            publish_named(nullptr, 0);
            return KILN_ERR_UNAVAILABLE;
        }
    }
    return KILN_OK;
}

KilnResult KILN_CALL t_state(KilnBaseCountState* out) {
    if (!out || out->size < sizeof(KilnBaseCountState)) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!g_ready) kiln_rules_base_count::ready();
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    out->limit = out->hard = out->counted = -1;
    std::string why = g_off;
    if (why.empty()) {
        out->hard = static_cast<int32_t>(L.hard);
        const int64_t limit = limit_now();
        out->limit = limit < 0 || limit > 0x7fffffff ? -1 : static_cast<int32_t>(limit);
        out->room = static_cast<int32_t>(room_of(out->limit, L.hard));
        out->named = g_named.load(std::memory_order_relaxed);
        out->counted = g_last_counted.load(std::memory_order_relaxed);
        out->left_out = g_last_left.load(std::memory_order_relaxed);
        out->steps = g_steps.load(std::memory_order_relaxed);
        out->skipped = g_skipped.load(std::memory_order_relaxed);
        if (const uint32_t broken = g_broken.load(std::memory_order_relaxed)) {
            out->state = KILN_BASE_COUNT_STOPPED;
            why = broken == 2 ? "home_base_count's BaseIdComponent is smaller than the abandoned flag's offset"
                              : "the stage could not use home_base_count's view of its slots";
        } else if (!g_before) {
            out->state = g_want ? KILN_BASE_COUNT_PENDING : KILN_BASE_COUNT_IDLE;
            why = g_want ? g_detail : "";
        } else {
            std::string w1, w2, w3;
            const uint32_t a = wrap_state(g_before, &w1), b = wrap_state(g_after, &w2), c = wrap_state(g_progress, &w3);
            out->state = a == KILN_BASE_COUNT_STOPPED || b == KILN_BASE_COUNT_STOPPED || c == KILN_BASE_COUNT_STOPPED
                             ? KILN_BASE_COUNT_STOPPED
                         : a == KILN_BASE_COUNT_PENDING || b == KILN_BASE_COUNT_PENDING || c == KILN_BASE_COUNT_PENDING
                             ? KILN_BASE_COUNT_PENDING
                             : KILN_BASE_COUNT_ACTIVE;
            why = !w1.empty() ? w1 : !w2.empty() ? w2 : w3;
            if (out->state == KILN_BASE_COUNT_PENDING) why = "the stages apply in the server world's next Pre";
        }
    } else {
        out->state = KILN_BASE_COUNT_OFF;
    }
    std::snprintf(out->detail, sizeof out->detail, "%s", why.c_str());
    return KILN_OK;
}

const KilnBaseCountApi kTable = {{sizeof(KilnBaseCountApi), KILN_BASE_COUNT_VERSION}, &t_set, &t_state};

}  // namespace

void ready() {
    if (g_ready || !g_api) return;
    g_ready = true;
    W = static_cast<const KilnWorldApi*>(g_api->service(ks(KILN_WORLD_SERVICE), 4));
    if (g_off.empty() && !wraps_api()) g_off = "kiln.world has no program wraps here";
    if (g_off.empty()) {
        KilnHandle h = 0;
        g_api->subscribe_world(g_owner, &on_world, nullptr, &h);
        g_api->subscribe_tick(g_owner, KILN_TICK_PRE, &on_pre, nullptr, &h);
        g_api->subscribe_tick(g_owner, KILN_TICK_POST, &on_post, nullptr, &h);
        logf(KILN_LOG_INFO, "base count: altars can be left out of the game's count (%lld base structures; stages made on demand)",
             static_cast<long long>(L.hard));
    } else {
        logf(KILN_LOG_INFO, "base count: OFF: %s", g_off.c_str());
    }
}

KilnResult publish(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
    g_ready = false;
    W = nullptr;
    if (!gf::bound() && api) gf::bind_from(api);
    g_off = resolve();
    // kiln-rules.dll loads alphabetically before kiln-world.dll; only finish here if kiln.world is already registered
    // (or sigdb already ruled this build out), otherwise on_ready() calls ready() once every service has loaded.
    if (!g_off.empty() || api->service(ks(KILN_WORLD_SERVICE), 4) != nullptr) ready();
    return api->register_service(owner, ks(KILN_BASE_COUNT_SERVICE), &kTable);
}

}  // namespace kiln_rules_base_count
