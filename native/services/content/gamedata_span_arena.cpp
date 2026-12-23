// SPDX-License-Identifier: MIT
// gate: binder definitions (extends the ECS template span arena with Kiln-owned overflow slabs on RegisterTemplateInfo and frees them on DestroyTemplateStorage, #272)
// gate: raw-function Hooks gamedata/RegisterTemplateInfo and gamedata/DestroyTemplateStorage via kiln.hooks detour_typed_checked with original-byte verification at on_ready before any world loads
#include "gamedata_span_arena.h"
#include "gamedata_template_room.h"
#include "ground_start.h"

#include "services/kiln_caps.h"
#include "services/kiln_hooks.h"

#include <atomic>
#include <cinttypes>
#include <cstdio>
#include <cstring>
#include <string>

namespace kc::gd::span_arena {
namespace {

constexpr char kLayoutCap[] = "gamedata.template_span_layout";
constexpr char kOverflowCap[] = "gamedata.template_span_overflow";
constexpr char kRegSymbol[] = "gamedata/RegisterTemplateInfo";
constexpr char kAllocSymbol[] = "gamedata/SpanArenaAlloc";
constexpr char kDtorSymbol[] = "gamedata/DestroyTemplateStorage";
constexpr char kSetCapSymbol[] = "gamedata/SpanArenaSetCapacity";

constexpr size_t kRegCheckSize = 32;      // kiln-game-value: not a game value: detour entry verification window
constexpr size_t kDtorCheckSize = 0x64;   // kiln-game-value: sigdb gamedata/DestroyTemplateStorage
constexpr size_t kSetCapHeadSize = 0x80;  // kiln-game-value: sigdb @gamedata/SpanArenaSetCapacity.inline_reset
constexpr size_t kEpilogueSize = 26;      // kiln-game-value: sigdb @gamedata/SpanArenaSetCapacity.inline_reset
constexpr size_t kAllocCheckSize = 0xb0;  // kiln-game-value: sigdb @gamedata/SpanArenaAlloc.fast

constexpr KilnSigArg kRegArgs[] = {
    {{"holder", 6}, KILN_SIG_PTR, 8},
    {{"data", 4}, KILN_SIG_PTR, 8},
    {{"guid", 4}, KILN_SIG_PTR, 8},
    {{"force", 5}, KILN_SIG_U8, 1},
};
constexpr KilnSig kRegSig = {sizeof(KilnSig), 4, kRegArgs, KILN_SIG_PTR, 8, 0, {}};

constexpr KilnSigArg kDtorArgs[] = {
    {{"storage", 7}, KILN_SIG_PTR, 8},
};
constexpr KilnSig kDtorSig = {sizeof(KilnSig), 1, kDtorArgs, KILN_SIG_VOID, 0, 0, {}};

struct RuntimeState {
    const KilnApi* api = nullptr;
    const KilnHooksApi* hooks = nullptr;
    KilnOwner owner = 0;
    KilnHandle reg_hook = 0;
    KilnHandle dtor_hook = 0;
    Manager* manager = nullptr;
    Layout readonly_layout{};
    bool has_readonly_layout = false;
    std::atomic_flag warned_refusal{};
};

RuntimeState& state() {
    static auto* s = new RuntimeState;
    return *s;
}

KilnStr kstr(const char* s) { return {s, std::strlen(s)}; }

void log_msg(int32_t level, const std::string& msg) {
    const auto& s = state();
    if (s.api && s.api->log) s.api->log(s.owner, level, KilnStr{msg.c_str(), msg.size()});
}

int32_t rd_i32(const uint8_t* p, size_t off) {
    int32_t v = 0;
    std::memcpy(&v, p + off, sizeof v);
    return v;
}

uint32_t rd_u32(const uint8_t* p, size_t off) {
    uint32_t v = 0;
    std::memcpy(&v, p + off, sizeof v);
    return v;
}

bool eq3(const uint8_t* p, size_t off, uint8_t a, uint8_t b, uint8_t c) {
    return p[off] == a && p[off + 1] == b && p[off + 2] == c;
}

bool eq2(const uint8_t* p, size_t off, uint8_t a, uint8_t b) { return p[off] == a && p[off + 1] == b; }

bool code_state_is(const KilnHooksApi* hooks, uintptr_t addr, size_t size, uint32_t expected) {
    uint32_t st = KILN_CODE_UNKNOWN;
    uint64_t gen = 0;
    return hooks->code_state(addr, size, &st, &gen) == KILN_OK && st == expected;
}

bool code_state_clean_or_managed(const KilnHooksApi* hooks, uintptr_t addr, size_t size) {
    uint32_t st = KILN_CODE_UNKNOWN;
    uint64_t gen = 0;
    return hooks->code_state(addr, size, &st, &gen) == KILN_OK &&
           (st == KILN_CODE_ORIGINAL || st == KILN_CODE_MANAGED);
}

// Independently verifies the original exe bytes of DestroyTemplateStorage, SpanArenaSetCapacity
// (inline-reset fast path jumping directly to `mov al, 1; ... ret` with no CALL), and SpanArenaAlloc.
bool verify_original_code(const KilnHooksApi* hooks, uintptr_t reg_addr, uintptr_t alloc_addr, uintptr_t dtor_addr,
                          uintptr_t setcap_addr, const Layout& l, size_t* setcap_span_out) {
    if (!hooks || hooks->header.size < offsetof(KilnHooksApi, code_state) + sizeof(hooks->code_state) ||
        !hooks->read_original || !hooks->code_state)
        return false;

    uint8_t dtor_code[kDtorCheckSize]{};
    if (hooks->read_original(dtor_addr, dtor_code, sizeof dtor_code) != KILN_OK) return false;
    // kiln-game-value: sigdb gamedata/DestroyTemplateStorage (xor r8d,r8d; lea rcx,[rdi+ts_span_arena]; xor edx,edx; call setcap)
    const bool dtor_call_ok =
        eq3(dtor_code, 0x1e, 0x45, 0x33, 0xc0) && eq3(dtor_code, 0x21, 0x48, 0x8d, 0x8f) &&
        rd_u32(dtor_code, 0x24) == static_cast<uint32_t>(l.ts_span_arena) &&
        eq2(dtor_code, 0x28, 0x33, 0xd2) && dtor_code[0x2a] == 0xe8 &&
        (dtor_addr + 0x2f + static_cast<intptr_t>(rd_i32(dtor_code, 0x2b))) == setcap_addr;
    // kiln-game-value: sigdb gamedata/DestroyTemplateStorage (zeroing span_alloc and span_grow after setCapacity)
    const bool dtor_clear_ok =
        eq3(dtor_code, 0x36, 0x48, 0x89, 0xb7) &&
        rd_u32(dtor_code, 0x39) == static_cast<uint32_t>(l.ts_span_alloc) &&
        eq3(dtor_code, 0x3d, 0x48, 0x8b, 0xcf) && eq3(dtor_code, 0x40, 0x48, 0x89, 0xb7) &&
        rd_u32(dtor_code, 0x43) == static_cast<uint32_t>(l.ts_span_grow);
    if (!dtor_call_ok || !dtor_clear_ok) return false;

    uint8_t sc_code[kSetCapHeadSize]{};
    if (hooks->read_original(setcap_addr, sc_code, sizeof sc_code) != KILN_OK) return false;
    // kiln-game-value: sigdb @gamedata/SpanArenaSetCapacity.entry (oldCap = [rcx+sarr_cap], newCap = rdx)
    const bool sc_entry_ok =
        eq3(sc_code, 0x09, 0x4c, 0x8b, 0x71) && sc_code[0x0c] == static_cast<uint8_t>(l.sarr_cap) &&
        eq3(sc_code, 0x0d, 0x48, 0x8b, 0xf2) && eq3(sc_code, 0x10, 0x48, 0x8b, 0xf9) &&
        eq3(sc_code, 0x13, 0x49, 0x3b, 0xd6) && eq2(sc_code, 0x16, 0x75, 0x0b);
    // kiln-game-value: sigdb @gamedata/SpanArenaSetCapacity.inline_reset (alloc bit0 test and inline_cap load)
    const bool sc_alloc_ok =
        eq3(sc_code, 0x2d, 0x4d, 0x85, 0xf6) && eq2(sc_code, 0x30, 0x74, 0x09) &&
        eq2(sc_code, 0x32, 0xf6, 0x41) && sc_code[0x34] == static_cast<uint8_t>(l.sarr_alloc) &&
        sc_code[0x35] == 0x01 && eq3(sc_code, 0x36, 0x49, 0x8b, 0xd6) && eq2(sc_code, 0x39, 0x74, 0x05) &&
        sc_code[0x3b] == 0xba && rd_u32(sc_code, 0x3c) == static_cast<uint32_t>(l.inline_cap);
    // kiln-game-value: sigdb @gamedata/SpanArenaSetCapacity.inline_reset (inline-reset fast path zeroes data/count/cap and jumps to epilogue)
    const bool sc_inline_ok =
        eq3(sc_code, 0x54, 0x49, 0x81, 0xfe) &&
        rd_u32(sc_code, 0x57) == static_cast<uint32_t>(l.inline_cap) &&
        eq2(sc_code, 0x5b, 0x77, 0x22) && eq3(sc_code, 0x5d, 0x48, 0x3b, 0xf2) &&
        eq2(sc_code, 0x60, 0x77, 0x1d) && eq2(sc_code, 0x62, 0x33, 0xdb) &&
        eq3(sc_code, 0x64, 0x4c, 0x89, 0x79) && sc_code[0x67] == static_cast<uint8_t>(l.sarr_count) &&
        eq3(sc_code, 0x68, 0x48, 0x85, 0xf6) && eq3(sc_code, 0x6b, 0x48, 0x89, 0x71) &&
        sc_code[0x6e] == static_cast<uint8_t>(l.sarr_cap) && eq3(sc_code, 0x6f, 0x48, 0x8d, 0x41) &&
        sc_code[0x72] == static_cast<uint8_t>(l.sarr_inline_buf) && eq3(sc_code, 0x73, 0x48, 0x0f, 0x45) &&
        sc_code[0x76] == 0xd8 && eq3(sc_code, 0x77, 0x48, 0x89, 0x19) && sc_code[0x7a] == 0xe9;
    if (!sc_entry_ok || !sc_alloc_ok || !sc_inline_ok) return false;
    // kiln-game-value: sigdb @gamedata/SpanArenaSetCapacity.inline_reset (rel32 target of jmp to return-true epilogue)
    const int32_t ep_rel = rd_i32(sc_code, 0x7b);
    if (ep_rel < 0 || static_cast<size_t>(ep_rel) > 4096) return false;
    // kiln-game-value: sigdb @gamedata/SpanArenaSetCapacity.inline_reset (next IP after 5-byte jmp at +0x7a)
    const uintptr_t ep_addr = setcap_addr + 0x7f + static_cast<uintptr_t>(ep_rel);
    const size_t sc_span = static_cast<size_t>(ep_addr - setcap_addr) + kEpilogueSize;
    if (sc_span > KILN_HOOKS_CODE_RANGE_MAX) return false;
    uint8_t ep_code[kEpilogueSize]{};
    if (hooks->read_original(ep_addr, ep_code, sizeof ep_code) != KILN_OK) return false;
    // Epilogue starts with `mov al, 1` and ends with `ret` with no direct call opcode inside.
    if (!eq2(ep_code, 0, 0xb0, 0x01) || ep_code[kEpilogueSize - 1] != 0xc3) return false;
    for (size_t i = 0; i + 1 < kEpilogueSize; ++i)
        if (ep_code[i] == 0xe8) return false;

    uint8_t alloc_code[kAllocCheckSize]{};
    if (hooks->read_original(alloc_addr, alloc_code, sizeof alloc_code) != KILN_OK) return false;
    // kiln-game-value: sigdb @gamedata/SpanArenaAlloc.fields (capacity check before bump fast path)
    const bool alloc_cmp_ok =
        eq3(alloc_code, 0x3d, 0x48, 0x8b, 0x51) && alloc_code[0x40] == static_cast<uint8_t>(l.sarr_count) &&
        eq3(alloc_code, 0x41, 0x4c, 0x8d, 0x41) && alloc_code[0x44] == static_cast<uint8_t>(l.sarr_cap) &&
        eq3(alloc_code, 0x45, 0x48, 0x03, 0xd6) && eq3(alloc_code, 0x4d, 0x49, 0x3b, 0x10) &&
        eq2(alloc_code, 0x50, 0x76, 0x31);
    // kiln-game-value: sigdb @gamedata/SpanArenaAlloc.fast (bump pointer fast path returning data + (count << entry_shift))
    const bool alloc_fast_ok =
        eq3(alloc_code, 0x83, 0x48, 0x8b, 0x4f) && alloc_code[0x86] == static_cast<uint8_t>(l.sarr_count) &&
        eq3(alloc_code, 0x94, 0x48, 0xc1, 0xe1) && alloc_code[0x97] == static_cast<uint8_t>(l.entry_shift) &&
        eq3(alloc_code, 0x98, 0x48, 0x03, 0x0f) && eq3(alloc_code, 0x9b, 0x48, 0x89, 0x47) &&
        alloc_code[0x9e] == static_cast<uint8_t>(l.sarr_count) && alloc_code[0xaf] == 0xc3;
    if (!alloc_cmp_ok || !alloc_fast_ok) return false;

    if (!code_state_is(hooks, dtor_addr, kDtorCheckSize, KILN_CODE_ORIGINAL) ||
        !code_state_is(hooks, setcap_addr, sc_span, KILN_CODE_ORIGINAL) ||
        !code_state_is(hooks, alloc_addr, kAllocCheckSize, KILN_CODE_ORIGINAL) ||
        !code_state_clean_or_managed(hooks, reg_addr, kRegCheckSize))
        return false;

    *setcap_span_out = sc_span;
    return true;
}

void log_outcome_once(const EnsureOutcome& o) {
    if (o.result == EnsureResult::OkSwitched) {
        char buf[256];
        std::snprintf(buf, sizeof buf,
                      "gamedata: template span arena full (%" PRIu64 " of %" PRIu64
                      " entries); switched world storage %p to Kiln slab #%zu (%" PRIu64 " entries)",
                      o.prior_used, o.prior_cap, reinterpret_cast<void*>(o.storage), o.slab_index, o.new_cap);
        log_msg(KILN_LOG_INFO, buf);
    } else if (o.result == EnsureResult::Refused && !o.detail.empty()) {
        auto& s = state();
        if (!s.warned_refusal.test_and_set(std::memory_order_relaxed))
            log_msg(KILN_LOG_WARN, "gamedata: template span overflow skipped: " + o.detail);
    }
}

KilnResult call_original_typed(KilnCallFrame* frame) {
    const auto& s = state();
    return s.hooks && s.hooks->call_original_frame ? s.hooks->call_original_frame(frame) : KILN_ERR_UNAVAILABLE;
}

uintptr_t KILN_CALL on_register_template(KilnCallFrame* frame, void*) {
    if (!frame || !active()) return KILN_TYPED_CONTINUE;
    // The template room first (gamedata_template_room.h): the world's table may move before its first template, and a full
    // one leaves the template out instead of letting the game read address 0.
    if (const auto before = template_room::bridge().before_register.load(std::memory_order_acquire);
        before && before(static_cast<uintptr_t>(frame->gpr[0]), static_cast<uintptr_t>(frame->gpr[2]))) {
        frame->rax = 0;
        return KILN_TYPED_SKIP;
    }
    Manager* mgr = state().manager;
    if (!mgr) return KILN_TYPED_CONTINUE;
    const EnsureOutcome o = mgr->ensure_room(static_cast<uintptr_t>(frame->gpr[0]), static_cast<uintptr_t>(frame->gpr[1]));
    if (o.result == EnsureResult::OkSwitched || o.result == EnsureResult::Refused) log_outcome_once(o);
    const uintptr_t guid_ptr = static_cast<uintptr_t>(frame->gpr[2]);
    if (ground_start::wants_guid_ptr(guid_ptr)) {
        const uintptr_t holder = static_cast<uintptr_t>(frame->gpr[0]);
        if (call_original_typed(frame) == KILN_OK && frame->rax != 0)
            ground_start::after_register(holder, static_cast<uintptr_t>(frame->rax));
    }
    return KILN_TYPED_CONTINUE;
}

uintptr_t KILN_CALL on_destroy_storage(KilnCallFrame* frame, void*) {
    const auto& s = state();
    if (!frame || !s.hooks || !s.hooks->call_original_frame) return KILN_TYPED_CONTINUE;
    const uintptr_t ts = static_cast<uintptr_t>(frame->gpr[0]);
    // The game's own template table back before the destructor runs (gamedata_template_room.h).
    if (const auto before = template_room::bridge().before_destroy.load(std::memory_order_acquire); before && !before(ts)) {
        frame->rax = 0;
        return KILN_TYPED_SKIP;
    }
    const KilnResult rc = call_original_typed(frame);
    if (rc == KILN_OK && s.manager) {
        const size_t freed = s.manager->release_storage(ts);
        if (freed > 0) {
            char buf[160];
            std::snprintf(buf, sizeof buf, "gamedata: released %zu template span overflow slab(s) for destroyed world storage %p",
                          freed, reinterpret_cast<void*>(ts >= static_cast<uintptr_t>(s.manager->layout().tmpl_array)
                                                             ? ts - static_cast<uintptr_t>(s.manager->layout().tmpl_array)
                                                             : 0));
            log_msg(KILN_LOG_INFO, buf);
        }
    }
    return KILN_TYPED_CONTINUE;
}

bool prepare_when_active(uintptr_t holder, uintptr_t data, std::string* err) {
    Manager* mgr = state().manager;
    if (!mgr) {
        if (err) *err = "the template span manager is unavailable";
        return false;
    }
    const EnsureOutcome o = mgr->ensure_room(holder, data);
    if (o.result == EnsureResult::OkFast || o.result == EnsureResult::OkSwitched || o.result == EnsureResult::NoOp) {
        if (o.result == EnsureResult::OkSwitched) log_outcome_once(o);
        return true;
    }
    log_outcome_once(o);
    // A failed read or incomplete switch cannot be cleared by a second, weaker count-only check.
    if (err) *err = "cannot reserve template spans (" + std::to_string(o.prior_used) + " of " +
                    std::to_string(o.prior_cap) + "): " + o.detail;
    return false;
}

bool prepare_when_readonly(uintptr_t holder, uintptr_t data, std::string* err) {
    const auto& s = state();
    if (!s.has_readonly_layout) return true;
    const Layout& l = s.readonly_layout;
    const MemoryOps mem = default_memory_ops();
    uintptr_t storage = 0;
    uint32_t comp_count = 0;
    const auto unreadable = [err] {
        if (err) *err = "cannot verify the world's template span arena";
        return false;
    };
    if (!holder || !data || !mem.read(holder, &storage, sizeof storage, mem.user) || !storage ||
        !mem.read(data + static_cast<uintptr_t>(l.tmplres_comp_count), &comp_count, sizeof comp_count, mem.user))
        return unreadable();
    const uint64_t needed = static_cast<uint64_t>(comp_count) * 2ull;
    if (needed == 0) return true;
    const uintptr_t arena = storage + static_cast<uintptr_t>(l.span_arena);
    uint64_t count = 0, cap = 0, alloc = 0;
    if (!mem.read(arena + static_cast<uintptr_t>(l.sarr_count), &count, sizeof count, mem.user) ||
        !mem.read(arena + static_cast<uintptr_t>(l.sarr_cap), &cap, sizeof cap, mem.user) ||
        !mem.read(arena + static_cast<uintptr_t>(l.sarr_alloc), &alloc, sizeof alloc, mem.user))
        return unreadable();
    // Match the active manager's header checks. An external allocator can grow an empty array, but
    // cannot fix a missing buffer when the bump path already sees capacity.
    uintptr_t buffer = 0;
    if (count > cap || !mem.read(arena, &buffer, sizeof buffer, mem.user) || (cap && !buffer)) return unreadable();
    if (alloc != 0) return true;
    if (cap > static_cast<uint64_t>(l.inline_cap)) return unreadable();
    if (cap - count >= needed) return true;
    if (err) {
        *err = "the world's template span arena is full (" + std::to_string(count) + " of " + std::to_string(cap) +
               ", needs up to " + std::to_string(needed) + ")";
    }
    return false;
}

struct Status {
    uint32_t reason = KILN_CAP_REASON_FAULTED;
    std::string text;
};

void capture_readonly_fallback(const KilnApi* api) {
    auto& s = state();
    // Only offsets this build verified: a lost layout feature (a pattern failed on a new exe) or a build record's hold on it
    // leaves single constants that may still resolve, and a refusal read through them could turn away good clones.
    if (!api->feature || !api->feature(kstr(kLayoutCap))) return;
    Layout l{};
    const auto cst = [&](const char* name, int64_t& v) { return api->constant(kstr(name), &v) == KILN_OK; };
    if (cst("gamedata/span.arena", l.span_arena) && cst("gamedata/tmplres.comp_count", l.tmplres_comp_count) &&
        cst("gamedata/sarr.count", l.sarr_count) && cst("gamedata/sarr.cap", l.sarr_cap) &&
        cst("gamedata/sarr.alloc", l.sarr_alloc) && cst("gamedata/span.inline_cap", l.inline_cap) &&
        l.inline_cap > 0 && l.span_arena > 0 && l.tmplres_comp_count >= 0 &&
        l.sarr_count > 0 && l.sarr_cap > 0 && l.sarr_alloc > 0) {
        s.readonly_layout = l;
        s.has_readonly_layout = true;
        if (!runtime_bridge().active.load(std::memory_order_acquire))
            runtime_bridge().prepare.store(&prepare_when_readonly, std::memory_order_release);
    }
}

Status install(const KilnApi* api, KilnOwner owner, const KilnCapsApi* caps) {
    auto& s = state();
    s.api = api;
    s.owner = owner;
    capture_readonly_fallback(api);

    if (active()) return {KILN_CAP_REASON_NONE, "template span arena spills cleanly into Kiln-owned slabs"};
    if (kiln_caps_held(caps, kstr(kOverflowCap)))
        return {KILN_CAP_REASON_POLICY, "template span arena overflow is held"};

    for (const char* name : {"kiln.hooks", "hooks.read_original", "hooks.code_state", kLayoutCap}) {
        KilnCapRow row{};
        row.size = sizeof row;
        if (caps->find(kstr(name), &row) != KILN_OK)
            return {KILN_CAP_REASON_SERVICE_MISSING, std::string("missing capability ") + name};
        if (row.state != KILN_CAP_AVAILABLE) {
            std::string why = std::string(name) + " is unavailable";
            if (row.text.ptr && row.text.len) why += ": " + std::string(row.text.ptr, row.text.len);
            return {row.reason, why};
        }
    }

    const auto* hooks = static_cast<const KilnHooksApi*>(api->service(kstr(KILN_HOOKS_SERVICE), KILN_HOOKS_VERSION));
    if (!hooks || hooks->header.version < KILN_HOOKS_VERSION ||
        hooks->header.size < offsetof(KilnHooksApi, code_state) + sizeof(hooks->code_state) ||
        !hooks->detour_typed_checked || !hooks->call_original_frame || !hooks->revoke)
        return {KILN_CAP_REASON_FAULTED, "kiln.hooks v2 typed checked installation is unavailable"};

    uintptr_t reg_addr = 0, alloc_addr = 0, dtor_addr = 0, setcap_addr = 0;
    Layout l{};
    const auto sym = [&](const char* name, uintptr_t& out) { return api->symbol(kstr(name), &out) == KILN_OK && out != 0; };
    const auto cst = [&](const char* name, int64_t& out) { return api->constant(kstr(name), &out) == KILN_OK; };
    if (!api->feature(kstr(kLayoutCap)) ||
        !sym(kRegSymbol, reg_addr) || !sym(kAllocSymbol, alloc_addr) ||
        !sym(kDtorSymbol, dtor_addr) || !sym(kSetCapSymbol, setcap_addr) ||
        !cst("gamedata/tmpl.array", l.tmpl_array) || !cst("gamedata/span.arena", l.span_arena) ||
        !cst("gamedata/tmplres.comp_count", l.tmplres_comp_count) ||
        !cst("gamedata/sarr.count", l.sarr_count) || !cst("gamedata/sarr.cap", l.sarr_cap) ||
        !cst("gamedata/sarr.grow", l.sarr_grow) || !cst("gamedata/sarr.alloc", l.sarr_alloc) ||
        !cst("gamedata/sarr.inline_buf", l.sarr_inline_buf) ||
        !cst("gamedata/span.entry_shift", l.entry_shift) || !cst("gamedata/span.inline_cap", l.inline_cap) ||
        !cst("gamedata/ts.span_arena", l.ts_span_arena) || !cst("gamedata/ts.span_grow", l.ts_span_grow) ||
        !cst("gamedata/ts.span_alloc", l.ts_span_alloc) || !l.valid())
        return {KILN_CAP_REASON_SYMBOL_MISSING, "the template span arena layout could not be verified"};

    size_t setcap_span = 0;
    if (!verify_original_code(hooks, reg_addr, alloc_addr, dtor_addr, setcap_addr, l, &setcap_span))
        return {KILN_CAP_REASON_FAULTED,
                "original bytes of DestroyTemplateStorage, SpanArenaSetCapacity or SpanArenaAlloc could not be verified"};

    s.hooks = hooks;
    if (!s.dtor_hook && !s.reg_hook) {
        delete s.manager;
        s.manager = new Manager(l);
    }

    KilnHookOrder dtor_order{};
    dtor_order.size = sizeof dtor_order;
    dtor_order.priority = 1000000;
    dtor_order.label = kstr(kDtorSymbol);
    KilnHandle dtor_h = 0;
    if (hooks->detour_typed_checked(owner, dtor_addr, &dtor_order, &kDtorSig, &on_destroy_storage, nullptr, &dtor_h) != KILN_OK)
        return {KILN_CAP_REASON_FAULTED, "checked detour on DestroyTemplateStorage failed"};

    KilnHookOrder reg_order{};
    reg_order.size = sizeof reg_order;
    reg_order.priority = -1000000;
    reg_order.label = kstr(kRegSymbol);
    KilnHandle reg_h = 0;
    if (hooks->detour_typed_checked(owner, reg_addr, &reg_order, &kRegSig, &on_register_template, nullptr, &reg_h) != KILN_OK) {
        hooks->revoke(dtor_h);
        return {KILN_CAP_REASON_FAULTED, "checked detour on RegisterTemplateInfo failed"};
    }

    if (!code_state_is(hooks, dtor_addr, kDtorCheckSize, KILN_CODE_MANAGED) ||
        !code_state_is(hooks, reg_addr, kRegCheckSize, KILN_CODE_MANAGED) ||
        !code_state_is(hooks, setcap_addr, setcap_span, KILN_CODE_ORIGINAL) ||
        !code_state_is(hooks, alloc_addr, kAllocCheckSize, KILN_CODE_ORIGINAL)) {
        hooks->revoke(reg_h);
        hooks->revoke(dtor_h);
        return {KILN_CAP_REASON_FAULTED, "template span arena code changed during hook installation"};
    }

    s.dtor_hook = dtor_h;
    s.reg_hook = reg_h;
    runtime_bridge().prepare.store(&prepare_when_active, std::memory_order_release);
    runtime_bridge().active.store(true, std::memory_order_release);
    return {KILN_CAP_REASON_NONE, "template span arena spills cleanly into Kiln-owned slabs"};
}

}  // namespace

void arm(const KilnApi* api, KilnOwner owner) {
    if (!api) return;
    ground_start::arm(api, owner);
    const auto* caps = static_cast<const KilnCapsApi*>(api->service(kstr(KILN_CAPS_SERVICE), KILN_CAPS_VERSION));
    if (!caps || caps->header.size < offsetof(KilnCapsApi, report) + sizeof(caps->report) || !caps->find || !caps->report) {
        api->log(owner, KILN_LOG_WARN, kstr("gamedata: template span overflow unavailable: kiln.caps is missing"));
        return;
    }
    const Status st = install(api, owner, caps);
    const bool ok = st.reason == KILN_CAP_REASON_NONE;
    if (caps->report(owner, kstr(kOverflowCap), ok ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE, st.reason,
                     KilnStr{st.text.c_str(), st.text.size()}) != KILN_OK)
        api->log(owner, KILN_LOG_WARN, kstr("gamedata: could not publish gamedata.template_span_overflow"));
    const std::string line = std::string("gamedata: template span overflow: ") + st.text;
    api->log(owner, ok ? KILN_LOG_INFO : KILN_LOG_WARN, KilnStr{line.c_str(), line.size()});
}

}  // namespace kc::gd::span_arena
