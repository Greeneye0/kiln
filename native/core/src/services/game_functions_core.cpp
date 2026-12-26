// SPDX-License-Identifier: MIT
// gate: binder raw (kiln.gate.functions portable core multiplexer engine)
// Portable C++20 core multiplexer for kiln.gate.functions v1 (game_functions_core.h).
#include "game_functions_core.h"
#include "game_functions_dynamic_host.h"
#include "community_site.h"
#include "hooks_timing.h"

#include <algorithm>
#include <atomic>
#include <bit>
#include <chrono>
#include <cstdio>
#include <cstring>
#include <exception>
#include <limits>
#include <map>
#include <mutex>
#include <new>
#include <optional>
#include <stdexcept>
#include <string>
#include <string_view>
#include <thread>
#include <type_traits>
#include <unordered_map>
#include <utility>
#include <vector>

#include "nlohmann/json.hpp"

// TSan (GCC defines __SANITIZE_THREAD__; clang only reports it through __has_feature): the seq_cst EBR fallback.
#if defined(__SANITIZE_THREAD__)
#define KILN_GF_TSAN 1
#elif defined(__has_feature)
#if __has_feature(thread_sanitizer)
#define KILN_GF_TSAN 1
#endif
#endif

#if defined(_WIN32)
// Declared as <windows.h> does (HMODULE = HINSTANCE__*, FARPROC = INT_PTR (WINAPI*)()), so the two never conflict.
struct HINSTANCE__;
extern "C" __declspec(dllimport) void __stdcall FlushProcessWriteBuffers(void);
using KilnGfFarProc = long long(__stdcall*)();
extern "C" __declspec(dllimport) HINSTANCE__* __stdcall GetModuleHandleW(const wchar_t* module_name);
extern "C" __declspec(dllimport) KilnGfFarProc __stdcall GetProcAddress(HINSTANCE__* module, const char* proc_name);
#elif defined(__linux__) && !defined(KILN_GF_TSAN)
#include <linux/membarrier.h>
#include <sys/syscall.h>
#include <unistd.h>
#endif

#if defined(_MSC_VER)
#define KILN_GF_NOINLINE __declspec(noinline)
#define KILN_GF_ALWAYS_INLINE __forceinline
#elif defined(__GNUC__) || defined(__clang__)
#define KILN_GF_NOINLINE __attribute__((noinline))
#define KILN_GF_ALWAYS_INLINE __attribute__((always_inline)) inline
#else
#define KILN_GF_NOINLINE
#define KILN_GF_ALWAYS_INLINE inline
#endif

namespace kiln::gate {

void apply_reg_write_mask(KilnRegisters* dst, const KilnRegisters& src, uint64_t mask) noexcept {
    if (!dst || mask == 0) return;
    static_assert(offsetof(KilnRegisters, xmm0) == 0 && offsetof(KilnRegisters, xmm15) == 15 * sizeof(KilnXmm),
                  "KilnRegisters xmm0..xmm15 contiguous");
    static constexpr uint16_t kGprOff[19] = {
        static_cast<uint16_t>(offsetof(KilnRegisters, rax)),            // bit 16
        static_cast<uint16_t>(offsetof(KilnRegisters, rbx)),            // bit 17
        static_cast<uint16_t>(offsetof(KilnRegisters, rcx)),            // bit 18
        static_cast<uint16_t>(offsetof(KilnRegisters, rdx)),            // bit 19
        static_cast<uint16_t>(offsetof(KilnRegisters, rsi)),            // bit 20
        static_cast<uint16_t>(offsetof(KilnRegisters, rdi)),            // bit 21
        static_cast<uint16_t>(offsetof(KilnRegisters, rbp)),            // bit 22
        static_cast<uint16_t>(offsetof(KilnRegisters, rsp)),            // bit 23
        static_cast<uint16_t>(offsetof(KilnRegisters, r8)),             // bit 24
        static_cast<uint16_t>(offsetof(KilnRegisters, r9)),             // bit 25
        static_cast<uint16_t>(offsetof(KilnRegisters, r10)),            // bit 26
        static_cast<uint16_t>(offsetof(KilnRegisters, r11)),            // bit 27
        static_cast<uint16_t>(offsetof(KilnRegisters, r12)),            // bit 28
        static_cast<uint16_t>(offsetof(KilnRegisters, r13)),            // bit 29
        static_cast<uint16_t>(offsetof(KilnRegisters, r14)),            // bit 30
        static_cast<uint16_t>(offsetof(KilnRegisters, r15)),            // bit 31
        static_cast<uint16_t>(offsetof(KilnRegisters, rflags)),         // bit 32
        static_cast<uint16_t>(offsetof(KilnRegisters, trampoline_rsp)), // bit 33
        static_cast<uint16_t>(offsetof(KilnRegisters, rip)),            // bit 34
    };
    auto* dbytes = reinterpret_cast<uint8_t*>(dst);
    const auto* sbytes = reinterpret_cast<const uint8_t*>(&src);

    uint32_t xmms = static_cast<uint32_t>(mask & 0xFFFFu);
    while (xmms != 0) {
        const unsigned b = static_cast<unsigned>(std::countr_zero(xmms));
        xmms &= xmms - 1;
        std::memcpy(dbytes + static_cast<size_t>(b) * 16, sbytes + static_cast<size_t>(b) * 16, 16);
    }
    uint32_t gprs = static_cast<uint32_t>((mask >> 16) & 0x7FFFFu);
    while (gprs != 0) {
        const unsigned i = static_cast<unsigned>(std::countr_zero(gprs));
        gprs &= gprs - 1;
        const size_t off = kGprOff[i];
        std::memcpy(dbytes + off, sbytes + off, sizeof(uintptr_t));
    }
}

namespace {

// The shortest physical patch Kiln writes (jmp rel32). A hook already installed counts with its real length
// (Env::patch_len); a new one is only known once written, so it counts with this lower bound.
constexpr uintptr_t kMinPatchBytes = 5u;
constexpr uintptr_t kFuncBodyWindow = 0x4000u;
constexpr uint32_t kKnownSubFlags = KILN_GF_SUB_CHECKED | KILN_GF_SUB_ADVANCED_MOD | KILN_GF_SUB_NO_CALLER;
constexpr uint32_t kKnownTapSubFlags = kKnownSubFlags | KILN_GF_SUB_TYPED_ISOLATED;
constexpr uint32_t kKnownCallExFlags = KILN_GF_CALL_EX_BYPASS_ALL | KILN_GF_CALL_EX_DOWNSTREAM;
constexpr uint32_t kNoIndex = std::numeric_limits<uint32_t>::max();
constexpr uint16_t kNoCallerSlot = 0xFFFFu;
constexpr uint32_t kMaxLutSpan = 16384u;
constexpr uint32_t kHotTapTypedIsolated = 1u << 0;
// The engine boundary (kiln_gate_functions.h): the lowest priority, the innermost position of an entry chain.
constexpr int32_t kEngineBoundary = std::numeric_limits<int32_t>::min();

// Stored as uint64_t fields rather than uint8_t byte arrays so MSVC /GS does not emit stack cookies on hot frames.
struct SavedArgs {
    uint64_t gpr[4];
    uint64_t xmm[8];
};
// kiln-game-value: not a game value: the size of Kiln's own hot-path record, checked so it stays cache-line packed
static_assert(sizeof(SavedArgs) == 96 && offsetof(KilnCallFrame, gpr) == 0 && offsetof(KilnCallFrame, xmm) == 32);

struct SavedXmm {
    uint64_t lo = 0;
    uint64_t hi = 0;
};
// kiln-game-value: not a game value: x86-64 XMM register width (16 bytes), matching KilnCallFrame::ret_xmm
static_assert(sizeof(SavedXmm) == 16);

inline std::string_view sv(KilnStr s) noexcept {
    return s.ptr && s.len ? std::string_view(s.ptr, s.len) : std::string_view();
}

inline bool str_valid(KilnStr s) noexcept { return s.len == 0 || s.ptr != nullptr; }

inline std::string safe_cstr(const char* p) { return p ? std::string(p) : std::string(); }

inline bool side_matches(uint32_t env_side, uint32_t func_side_mask) noexcept {
    const uint32_t bit = (env_side == KILN_SIDE_SERVER) ? KILN_GF_SIDE_SERVER
                         : (env_side == KILN_SIDE_CLIENT) ? KILN_GF_SIDE_CLIENT
                                                          : 0u;
    return (func_side_mask & bit) != 0;
}

inline uintptr_t compute_rva(uintptr_t addr, uintptr_t base, size_t size) noexcept {
    if (!addr || !base || addr < base) return 0;
    if (size != 0 && addr >= base + size) return 0;
    return addr - base;
}

template <size_t N>
void copy_field(char (&dst)[N], std::string_view src) noexcept {
    const size_t n = std::min(src.size(), N - 1);
    if (n) std::memcpy(dst, src.data(), n);
    dst[n] = '\0';
}

KilnResult copy_out(const std::string& text, char* buf, size_t cap, size_t* out_len) noexcept {
    if (!buf && cap > 0) return KILN_ERR_INVALID_ARGUMENT;
    if (out_len) *out_len = text.size();
    if (cap > 0) {
        const size_t n = std::min(text.size(), cap - 1);
        if (n) std::memcpy(buf, text.data(), n);
        buf[n] = '\0';
    }
    return text.size() + 1 <= cap ? KILN_OK : KILN_ERR_BUFFER_TOO_SMALL;
}

std::string hex_str(uintptr_t v) {
    char b[32];
    std::snprintf(b, sizeof(b), "0x%llx", static_cast<unsigned long long>(v));
    return b;
}

const char* side_name_of(uint32_t side_mask) noexcept {
    if (side_mask == KILN_GF_SIDE_SERVER) return "server";
    if (side_mask == KILN_GF_SIDE_CLIENT) return "client";
    if (side_mask == KILN_GF_SIDE_BOTH) return "both";
    return "unknown";
}

const char* stability_name_of(uint32_t st) noexcept {
    switch (st) {
        case KILN_GF_STABILITY_INTERNAL: return "internal";
        case KILN_GF_STABILITY_SERVICE: return "service";
        case KILN_GF_STABILITY_ADVANCED: return "advanced";
        default: return "unknown";
    }
}

const char* state_name_of(uint32_t st) noexcept {
    switch (st) {
        case KILN_GF_STATE_UNRESOLVED: return "unresolved";
        case KILN_GF_STATE_RESOLVED: return "resolved";
        case KILN_GF_STATE_HOOKED: return "hooked";
        case KILN_GF_STATE_FAULTED: return "faulted";
        case KILN_GF_STATE_UNAVAILABLE: return "unavailable";
        default: return "unknown";
    }
}

const char* phase_name_of(uint32_t ph) noexcept {
    switch (ph) {
        case KILN_GF_PHASE_OBSERVE: return "observe";
        case KILN_GF_PHASE_BEFORE: return "before";
        case KILN_GF_PHASE_AFTER: return "after";
        case KILN_GF_PHASE_OVERRIDE: return "override";
        default: return "unknown";
    }
}

const char* tap_mode_name_of(uint32_t m) noexcept {
    return m == KILN_GF_TAP_MODIFY ? "modify" : "observe";
}

uint32_t phase_required_mode(uint32_t phase) noexcept {
    switch (phase) {
        case KILN_GF_PHASE_OBSERVE: return KILN_GF_MODE_OBSERVE;
        case KILN_GF_PHASE_BEFORE: return KILN_GF_MODE_BEFORE;
        case KILN_GF_PHASE_AFTER: return KILN_GF_MODE_AFTER;
        case KILN_GF_PHASE_OVERRIDE: return KILN_GF_MODE_OVERRIDE;
        default: return 0u;
    }
}

struct SubRecord {
    KilnHandle handle = 0;
    KilnOwner owner = 0;
    uint32_t phase = 0;
    int32_t priority = 0;
    uint64_t seq = 0;
    bool boundary = false;  // Kiln's own subscription at kEngineBoundary: innermost of its priority (chain_outer)
    bool catalog = false;   // copied observation of a completed live operation only
    bool needs_caller = true;  // false when subscribed with KILN_GF_SUB_NO_CALLER
    std::string owner_name;
    std::string label;
    KilnGameFuncFn fn = nullptr;
    void* user = nullptr;
    KilnGameFuncDestroyFn destroy_user = nullptr;
    KilnGameFuncDisabledFn on_disabled = nullptr;  // called by disable_faulted only
    void* account = nullptr;  // env.subscriber_account: this subscription's handler time (null: on the link)
    std::atomic<bool> active{true};
    std::atomic<bool> faulted{false};
    bool suspended = false;  // under mu: paused during native-mod reload

    ~SubRecord() {
        if (destroy_user) destroy_user(user);
    }
};

struct TapSubRecord {
    KilnHandle handle = 0;
    KilnOwner owner = 0;
    uint32_t mode = 0;
    int32_t priority = 0;
    uint32_t hot_flags = 0;  // kHotTapTypedIsolated when accepted
    bool needs_caller = true;  // false when subscribed with KILN_GF_SUB_NO_CALLER
    uint64_t seq = 0;
    std::string owner_name;
    std::string label;
    KilnGameTapFn fn = nullptr;
    void* user = nullptr;
    KilnGameFuncDestroyFn destroy_user = nullptr;
    KilnGameFuncDisabledFn on_disabled = nullptr;  // called by disable_faulted only
    void* account = nullptr;  // env.subscriber_account: this subscription's handler time (null: on the link)
    std::atomic<bool> active{true};
    std::atomic<bool> faulted{false};
    bool suspended = false;  // under mu: paused during native-mod reload

    ~TapSubRecord() {
        if (destroy_user) destroy_user(user);
    }
};

struct FakeRecord {
    KilnHandle handle = 0;
    KilnGameFuncFakeFn fn = nullptr;
    void* user = nullptr;
};

struct HotSub {
    KilnGameFuncFn fn = nullptr;
    void* user = nullptr;
    void* account = nullptr;
    KilnHandle handle = 0;
};
// kiln-game-value: not a game value: the size of Kiln's own hot-path record, checked so it stays cache-line packed
static_assert(sizeof(HotSub) == 32);

struct SubMeta {
    KilnOwner owner = 0;
    uint64_t seq = 0;
    SubRecord* rec = nullptr;
    int32_t priority = 0;
    bool boundary = false;
    bool catalog = false;
};
// kiln-game-value: not a game value: the size of Kiln's own hot-path record, checked so it stays cache-line packed
static_assert(sizeof(SubMeta) == 32);

// Chain order (kiln_gate_functions.h): whether `a` sits above (outside) `b`. Priority DESC; at the same priority Kiln's
// own engine-boundary subscriptions sit innermost, below every other subscriber at kEngineBoundary, so a later one
// that is not Kiln's cannot edit the arguments after them or the result before them; then subscription order (seq
// ASC). A BEFORE runs on the way in (outermost first), an AFTER on the way out (innermost first).
template <class A, class B>
bool chain_outer(const A& a, const B& b) noexcept {
    if (a.priority != b.priority) return a.priority > b.priority;
    if (static_cast<bool>(a.boundary) != static_cast<bool>(b.boundary)) return !a.boundary;
    return a.seq < b.seq;
}

enum class PlanKind : uint8_t {
    Empty = 0,
    BeforeOnly = 1,
    BeforeAfterOnly = 2,
    AfterOnly = 3,
    ObserveOnly = 4,
    General = 5,
};

// A contributed plan has an explicit admission limit. Keep its reached bits on
// this invocation's stack, including during nesting. The unbounded v1 path below
// retains its original storage and reachability policy.
struct CommunityTrace {
    std::exception_ptr unwind;
    uint64_t reached[(CommunitySite::before_limit + 63) / 64]{};
    uint64_t entered[(CommunitySite::before_limit + 63) / 64]{};
    const uint32_t* pair_before = nullptr;
    KilnOwner winner = 0;
    KilnHandle original = 0;
    KilnGameFuncCall* call = nullptr;
    uint32_t before = 0;
    bool skipped = false;
    bool cancelled = false;
};

struct EntryPlan {
    PlanKind kind = PlanKind::Empty;
    bool needs_caller = false;
    bool has_fp_args = true;
    bool has_fp_ret = true;
    mutable std::atomic<uint8_t> any_disabled{0};
    uint32_t before_n = 0;
    uint32_t after_n = 0;
    uint32_t override_n = 0;
    uint32_t observe_n = 0;
    uint32_t total_n = 0;
    int32_t min_priority = std::numeric_limits<int32_t>::max();
    std::unique_ptr<HotSub[]> subs;
    std::unique_ptr<SubMeta[]> meta;
    std::vector<std::shared_ptr<SubRecord>> keep;
    // Independent of dispatch order. The plan keeps each of these records
    // alive for the same read epoch as the invocations themselves.
    std::vector<const SubRecord*> projections;

    const HotSub* before_subs() const noexcept { return subs.get(); }
    const SubMeta* before_meta() const noexcept { return meta.get(); }
    const HotSub* after_subs() const noexcept { return subs.get() + before_n; }
    const SubMeta* after_meta() const noexcept { return meta.get() + before_n; }
    const HotSub* override_subs() const noexcept { return subs.get() + before_n + after_n; }
    const SubMeta* override_meta() const noexcept { return meta.get() + before_n + after_n; }
    const HotSub* observe_subs() const noexcept { return subs.get() + before_n + after_n + override_n; }
    const SubMeta* observe_meta() const noexcept { return meta.get() + before_n + after_n + override_n; }
};

struct HotTapSub {
    KilnGameTapFn fn = nullptr;
    void* user = nullptr;
    void* account = nullptr;
    uint32_t mode = 0;
    uint32_t flags = 0;  // kHotTapTypedIsolated
};
// kiln-game-value: not a game value: the size of Kiln's own hot-path record, checked so it stays cache-line packed
static_assert(sizeof(HotTapSub) == 32);

struct TapSubMeta {
    KilnHandle handle = 0;
    KilnOwner owner = 0;
    TapSubRecord* rec = nullptr;
};

struct TapPlan {
    uint32_t count = 0;
    bool needs_caller = false;
    mutable std::atomic<uint8_t> any_disabled{0};
    std::unique_ptr<HotTapSub[]> subs;
    std::unique_ptr<TapSubMeta[]> meta;
    std::vector<std::shared_ptr<TapSubRecord>> keep;
};

constexpr uint32_t kAllEntryModes = KILN_GF_MODE_CALL | KILN_GF_MODE_OBSERVE | KILN_GF_MODE_BEFORE |
                                    KILN_GF_MODE_AFTER | KILN_GF_MODE_CANCEL | KILN_GF_MODE_OVERRIDE;
constexpr uint32_t kKnownDynFlags = KILN_GF_DYN_NATIVE_CALLABLE;
constexpr size_t kMaxDynamicIdLen = 256;
constexpr size_t kMaxDynamicOwnerLen = 64;
constexpr size_t kMaxDynamicVersionLen = 128;
constexpr size_t kMaxDynamicDisplayLen = 256;
constexpr size_t kMaxDynamicSubSummaries = 512;

// Portable FIPS 180-4 SHA-256 for deterministic cross-language dynamic stable_id derivation.
void sha256_hash(const uint8_t* data, size_t len, uint8_t out[32]) noexcept {
    static constexpr uint32_t k[64] = {
        0x428a2f98u, 0x71374491u, 0xb5c0fbcfu, 0xe9b5dba5u, 0x3956c25bu, 0x59f111f1u, 0x923f82a4u, 0xab1c5ed5u,
        0xd807aa98u, 0x12835b01u, 0x243185beu, 0x550c7dc3u, 0x72be5d74u, 0x80deb1feu, 0x9bdc06a7u, 0xc19bf174u,
        0xe49b69c1u, 0xefbe4786u, 0x0fc19dc6u, 0x240ca1ccu, 0x2de92c6fu, 0x4a7484aau, 0x5cb0a9dcu, 0x76f988dau,
        0x983e5152u, 0xa831c66du, 0xb00327c8u, 0xbf597fc7u, 0xc6e00bf3u, 0xd5a79147u, 0x06ca6351u, 0x14292967u,
        0x27b70a85u, 0x2e1b2138u, 0x4d2c6dfcu, 0x53380d13u, 0x650a7354u, 0x766a0abbu, 0x81c2c92eu, 0x92722c85u,
        0xa2bfe8a1u, 0xa81a664bu, 0xc24b8b70u, 0xc76c51a3u, 0xd192e819u, 0xd6990624u, 0xf40e3585u, 0x106aa070u,
        0x19a4c116u, 0x1e376c08u, 0x2748774cu, 0x34b0bcb5u, 0x391c0cb3u, 0x4ed8aa4au, 0x5b9cca4fu, 0x682e6ff3u,
        0x748f82eeu, 0x78a5636fu, 0x84c87814u, 0x8cc70208u, 0x90befffau, 0xa4506cebu, 0xbef9a3f7u, 0xc67178f2u,
    };
    uint32_t h[8] = {
        0x6a09e667u, 0xbb67ae85u, 0x3c6ef372u, 0xa54ff53au,
        0x510e527fu, 0x9b05688cu, 0x1f83d9abu, 0x5be0cd19u,
    };
    auto rotr = [](uint32_t x, unsigned n) noexcept -> uint32_t { return (x >> n) | (x << (32u - n)); };
    auto compress = [&](const uint8_t blk[64]) noexcept {
        uint32_t w[64];
        for (int i = 0; i < 16; ++i) {
            w[i] = (static_cast<uint32_t>(blk[i * 4]) << 24) |
                   (static_cast<uint32_t>(blk[i * 4 + 1]) << 16) |
                   (static_cast<uint32_t>(blk[i * 4 + 2]) << 8) |
                   static_cast<uint32_t>(blk[i * 4 + 3]);
        }
        for (int i = 16; i < 64; ++i) {
            const uint32_t s0 = rotr(w[i - 15], 7) ^ rotr(w[i - 15], 18) ^ (w[i - 15] >> 3);
            const uint32_t s1 = rotr(w[i - 2], 17) ^ rotr(w[i - 2], 19) ^ (w[i - 2] >> 10);
            w[i] = w[i - 16] + s0 + w[i - 7] + s1;
        }
        uint32_t a = h[0], b = h[1], c = h[2], d = h[3], e = h[4], f = h[5], g = h[6], hh = h[7];
        for (int i = 0; i < 64; ++i) {
            const uint32_t S1 = rotr(e, 6) ^ rotr(e, 11) ^ rotr(e, 25);
            const uint32_t ch = (e & f) ^ ((~e) & g);
            const uint32_t t1 = hh + S1 + ch + k[i] + w[i];
            const uint32_t S0 = rotr(a, 2) ^ rotr(a, 13) ^ rotr(a, 22);
            const uint32_t maj = (a & b) ^ (a & c) ^ (b & c);
            const uint32_t t2 = S0 + maj;
            hh = g; g = f; f = e; e = d + t1;
            d = c; c = b; b = a; a = t1 + t2;
        }
        h[0] += a; h[1] += b; h[2] += c; h[3] += d;
        h[4] += e; h[5] += f; h[6] += g; h[7] += hh;
    };

    size_t pos = 0;
    while (len - pos >= 64) {
        compress(data + pos);
        pos += 64;
    }
    uint8_t tail[128]{};
    const size_t rem = len - pos;
    if (rem > 0) std::memcpy(tail, data + pos, rem);
    tail[rem] = 0x80u;
    const size_t total_blocks = (rem + 9 <= 64) ? 1u : 2u;
    const uint64_t bit_len = static_cast<uint64_t>(len) * 8ull;
    const size_t len_off = total_blocks * 64u - 8u;
    for (int i = 0; i < 8; ++i) {
        tail[len_off + static_cast<size_t>(i)] = static_cast<uint8_t>((bit_len >> ((7 - i) * 8)) & 0xFFu);
    }
    compress(tail);
    if (total_blocks == 2u) compress(tail + 64);

    for (int i = 0; i < 8; ++i) {
        out[i * 4] = static_cast<uint8_t>((h[i] >> 24) & 0xFFu);
        out[i * 4 + 1] = static_cast<uint8_t>((h[i] >> 16) & 0xFFu);
        out[i * 4 + 2] = static_cast<uint8_t>((h[i] >> 8) & 0xFFu);
        out[i * 4 + 3] = static_cast<uint8_t>(h[i] & 0xFFu);
    }
}

uint32_t derive_dynamic_stable_id_impl(std::string_view id) noexcept {
    if (id.empty() || id.size() > kMaxDynamicIdLen) return 0u;
    static constexpr char kPrefix[] = "kiln.gameFunction.v1";  // includes trailing NUL (21 bytes)
    uint8_t buf[sizeof(kPrefix) + kMaxDynamicIdLen];
    std::memcpy(buf, kPrefix, sizeof(kPrefix));
    std::memcpy(buf + sizeof(kPrefix), id.data(), id.size());
    uint8_t digest[32];
    sha256_hash(buf, sizeof(kPrefix) + id.size(), digest);
    const uint32_t raw = static_cast<uint32_t>(digest[0]) |
                         (static_cast<uint32_t>(digest[1]) << 8) |
                         (static_cast<uint32_t>(digest[2]) << 16) |
                         (static_cast<uint32_t>(digest[3]) << 24);
    uint32_t sid = KILN_GF_DYNAMIC_ID_MIN | (raw & 0x7FFFFFFFu);
    if (sid > KILN_GF_DYNAMIC_ID_MAX) sid = KILN_GF_DYNAMIC_ID_MIN;
    return sid;
}

bool ascii_iequals(std::string_view a, std::string_view b) noexcept {
    if (a.size() != b.size()) return false;
    for (size_t i = 0; i < a.size(); ++i) {
        const unsigned char ca = static_cast<unsigned char>(a[i]);
        const unsigned char cb = static_cast<unsigned char>(b[i]);
        const unsigned char la = (ca >= 'A' && ca <= 'Z') ? static_cast<unsigned char>(ca + 32) : ca;
        const unsigned char lb = (cb >= 'A' && cb <= 'Z') ? static_cast<unsigned char>(cb + 32) : cb;
        if (la != lb) return false;
    }
    return true;
}

bool valid_dynamic_owner_id(std::string_view owner_id) noexcept {
    if (owner_id.empty() || owner_id.size() > kMaxDynamicOwnerLen) return false;
    const unsigned char c0 = static_cast<unsigned char>(owner_id[0]);
    if (!((c0 >= 'a' && c0 <= 'z') || (c0 >= '0' && c0 <= '9'))) return false;
    for (size_t i = 1; i < owner_id.size(); ++i) {
        const unsigned char c = static_cast<unsigned char>(owner_id[i]);
        if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '.' || c == '_' || c == '-')) return false;
    }
    if (ascii_iequals(owner_id, "kiln") || ascii_iequals(owner_id, "game") || ascii_iequals(owner_id, "native") ||
        ascii_iequals(owner_id, "permissions") || ascii_iequals(owner_id, "enshrouded")) {
        return false;
    }
    if (owner_id.starts_with("kiln.") || owner_id.starts_with("native.")) return false;
    return true;
}

bool valid_dynamic_canonical_id(std::string_view id, std::string_view owner_id) noexcept {
    if (!valid_dynamic_owner_id(owner_id)) return false;
    if (id.empty() || id.size() > kMaxDynamicIdLen) return false;
    if (id.size() <= owner_id.size() + 1) return false;
    if (!id.starts_with(owner_id) || id[owner_id.size()] != ':') return false;
    for (size_t i = owner_id.size() + 1; i < id.size(); ++i) {
        const unsigned char c = static_cast<unsigned char>(id[i]);
        if (c <= 0x20 || c >= 0x7F || c == ':' || c == '/' || c == '\\') return false;
    }
    return true;
}

std::string default_dynamic_display_name(std::string_view id) {
    std::string out;
    out.reserve(id.size() + 8);
    bool new_word = true;
    for (size_t i = 0; i < id.size(); ++i) {
        const char ch = id[i];
        if (ch == ':' || ch == '.' || ch == '_' || ch == '-') {
            if (!out.empty() && out.back() != ' ') out.push_back(' ');
            new_word = true;
            continue;
        }
        if (!new_word && ch >= 'A' && ch <= 'Z' && !out.empty() && out.back() != ' ') {
            out.push_back(' ');
            new_word = true;
        }
        if (new_word && ch >= 'a' && ch <= 'z') {
            out.push_back(static_cast<char>(ch - 'a' + 'A'));
            new_word = false;
        } else {
            out.push_back(ch);
            new_word = false;
        }
    }
    while (!out.empty() && out.back() == ' ') out.pop_back();
    return out.empty() ? std::string(id) : out;
}

struct DynamicSubSummaryCopy {
    uint32_t phase = 0;
    int32_t priority = 0;
    std::string owner;
    std::string label;
};

struct DynamicEntry {
    uint32_t stable_id = 0;
    uint64_t generation = 0;
    KilnOwner provider_owner = 0;
    std::string id;
    std::string owner_id;
    std::string display_name;
    std::string version;
    uint32_t side = 0;
    uint32_t thread = 0;
    uint32_t modes = 0;
    uint32_t dyn_flags = 0;
    uint32_t arg_count = 0;
    uint32_t stack_args = 0;
    bool side_ok = false;

    void* host_ctx = nullptr;
    dynamic_host::DynamicCallFn call_fn = nullptr;
    dynamic_host::DynamicOnSubscribeFn on_sub = nullptr;
    dynamic_host::DynamicOnUnsubscribeFn on_unsub = nullptr;
    dynamic_host::DynamicReleaseFn release_fn = nullptr;

    std::atomic<bool> frozen{false};
    std::atomic<bool> retired{false};
    std::atomic<uint32_t> state_fast{KILN_GF_STATE_UNAVAILABLE};
    std::atomic<uint64_t> call_count{0};
    std::atomic<uint64_t> fault_count{0};

    // Protected by GameFunctionsCore::Impl::mu
    uint32_t summary_state = KILN_GF_STATE_UNAVAILABLE;
    uint32_t subscriber_count = 0;
    uint32_t override_count = 0;
    uint32_t conflict_count = 0;
    std::vector<DynamicSubSummaryCopy> subscribers;
    std::vector<DynamicSubSummaryCopy> overrides;
    std::vector<std::shared_ptr<SubRecord>> native_subs;

    ~DynamicEntry() {
        if (release_fn && host_ctx) {
            try {
                release_fn(host_ctx);
            } catch (...) {
            }
        }
    }
};

enum class OrigMode : uint8_t { TestNoop, LiveHook, DirectTarget, DynamicHost };

struct OrigContext {
    static constexpr uint64_t kMagic = 0x4B47464F52494731ull;
    uint64_t magic = kMagic;
    GameFunctionsCore* core = nullptr;
    KilnGameFuncCall* expected_call = nullptr;
    KilnCallFrame* frame = nullptr;
    const FakeRecord* fake = nullptr;  // kept alive by the enclosing EBR ReadGuard or caller's shared_ptr
    OrigMode orig_mode = OrigMode::LiveHook;
    uint32_t func_idx = 0;
    uintptr_t direct_target = 0;
    uint32_t nstack = 0;
    dynamic_host::DynamicOrigFn dyn_orig_fn = nullptr;
    void* dyn_orig_ctx = nullptr;
    bool called = false;
    volatile bool in_original = false;
    KilnResult orig_rc = KILN_OK;
    uint64_t saved_rax = 0;
    SavedXmm saved_xmm0r{};
    OrigContext* prev = nullptr;
};

thread_local OrigContext* t_orig_top = nullptr;

struct OrigScope {
    OrigContext& ctx;
    explicit OrigScope(OrigContext& c) noexcept : ctx(c) {
        ctx.prev = t_orig_top;
        t_orig_top = &ctx;
    }
    ~OrigScope() noexcept {
        if (ctx.expected_call && ctx.expected_call->reserved == &ctx) ctx.expected_call->reserved = nullptr;
        t_orig_top = ctx.prev;
        ctx.magic = 0;
    }
    OrigScope(const OrigScope&) = delete;
    OrigScope& operator=(const OrigScope&) = delete;
};

enum class HandleKind : uint8_t { Entry, Tap, DynamicEntry, Wrap };

struct HandleEntry {
    HandleKind kind = HandleKind::Entry;
    uint32_t func_idx = 0;
    uint32_t tap_idx = 0;
    uint32_t dyn_stable_id = 0;
    uint64_t dyn_generation = 0;
};

// Active instance for GameFunctionsCore::table().
std::atomic<GameFunctionsCore*> g_bound_core{nullptr};

// ---- Per-thread single-writer slot pool for call_counts (zero LOCK XADD on hot call/prepare_call) -------------------
namespace count_pool {

constexpr size_t kDirectSlots = 64;

struct Pool {
    std::atomic<uint64_t> mask{0};

    size_t acquire() noexcept {
        uint64_t cur = mask.load(std::memory_order_acquire);
        while (cur != ~uint64_t{0}) {
            const unsigned bit = static_cast<unsigned>(std::countr_zero(~cur));
            const uint64_t next = cur | (uint64_t{1} << bit);
            if (mask.compare_exchange_weak(cur, next, std::memory_order_acq_rel, std::memory_order_acquire)) {
                return bit;
            }
        }
        return kDirectSlots;
    }

    void release(size_t idx) noexcept {
        if (idx < kDirectSlots) {
            mask.fetch_and(~(uint64_t{1} << idx), std::memory_order_release);
        }
    }
};

Pool& pool() noexcept {
    static auto* p = new Pool();
    return *p;
}

KILN_GF_NOINLINE size_t acquire_cold(size_t& cached_ref) noexcept {
    struct Releaser {
        size_t* cached;
        size_t idx;
        Releaser(size_t* c, size_t i) noexcept : cached(c), idx(i) {}
        ~Releaser() {
            *cached = kDirectSlots;
            pool().release(idx);
        }
    };
    const size_t idx = pool().acquire();
    static thread_local Releaser releaser(&cached_ref, idx);
    cached_ref = idx;
    return idx;
}

inline size_t thread_slot() noexcept {
    static thread_local size_t cached = ~size_t{0};
    if (cached == ~size_t{0}) [[unlikely]] {
        return acquire_cold(cached);
    }
    return cached;
}

}  // namespace count_pool

// ---- Read-side reclamation for dispatch (asymmetric epoch-based reclamation) ----------------------------------------
// On Windows (not Wine/Proton) and Linux without TSan (when membarrier PRIVATE_EXPEDITED is registered), ReadGuard uses
// plain relaxed/release stores + atomic_signal_fence(seq_cst) (ZERO LOCK XCHG on hot dispatch), while cold reclaim()
// issues FlushProcessWriteBuffers() / SYS_membarrier(MEMBARRIER_CMD_PRIVATE_EXPEDITED) before scanning
// min_active_epoch(). Under Wine/Proton (NtFlushProcessWriteBuffers is a FIXME stub returning success in Wine <= 10.0
// and Proton 8-10: no store-buffer flush, so a reader's epoch store could still be invisible to the scan while it
// loads the old plan), under TSan, or if membarrier is unavailable, both sides use seq_cst instead.
namespace ebr {

// Plan / fake pointer loads inside a ReadGuard. seq_cst (a plain MOV on x64, like acquire) so that on the symmetric
// path the seq_cst epoch store is ordered before them in the C++ model too (StoreLoad), not only by x86's XCHG.
inline constexpr std::memory_order kGuardedLoad = std::memory_order_seq_cst;

#if defined(_WIN32)
std::atomic<uint8_t> g_asymmetric_state{0};  // 0: uninit, 1: symmetric (Wine/Proton or forced), 2: asymmetric
KILN_GF_NOINLINE void ensure_asymmetric_init() noexcept {
    if (g_asymmetric_state.load(std::memory_order_acquire) != 0) return;
    // ntdll!wine_get_version: Wine/Proton (as clr.cpp, boot.cpp and hooks_gate.cpp detect it). Idempotent: racing
    // initializers compute the same answer; a forced symmetric mode (1) is never overwritten.
    HINSTANCE__* const nt = GetModuleHandleW(L"ntdll.dll");
    const bool native_win = nt != nullptr && GetProcAddress(nt, "wine_get_version") == nullptr;
    uint8_t expected = 0;
    g_asymmetric_state.compare_exchange_strong(expected, native_win ? uint8_t{2} : uint8_t{1}, std::memory_order_acq_rel);
}
KILN_GF_ALWAYS_INLINE bool use_asymmetric() noexcept {
    return g_asymmetric_state.load(std::memory_order_relaxed) == 2u;
}
inline void asymmetric_barrier() noexcept { FlushProcessWriteBuffers(); }
inline void force_symmetric() noexcept { g_asymmetric_state.store(1u, std::memory_order_seq_cst); }
#elif defined(__linux__) && !defined(KILN_GF_TSAN)
std::atomic<uint8_t> g_asymmetric_state{0};  // 0: uninit, 1: disabled, 2: enabled
KILN_GF_NOINLINE void ensure_asymmetric_init() noexcept {
    if (g_asymmetric_state.load(std::memory_order_acquire) != 0) return;
    static std::once_flag once;
    std::call_once(once, []() noexcept {
        bool ok = false;
        const long cmds = syscall(SYS_membarrier, MEMBARRIER_CMD_QUERY, 0);
        if (cmds >= 0 && (cmds & MEMBARRIER_CMD_PRIVATE_EXPEDITED) != 0) {
            ok = (syscall(SYS_membarrier, MEMBARRIER_CMD_REGISTER_PRIVATE_EXPEDITED, 0) == 0);
        }
        uint8_t expected = 0;  // a forced symmetric mode (1) is never overwritten
        g_asymmetric_state.compare_exchange_strong(expected, ok ? uint8_t{2} : uint8_t{1}, std::memory_order_acq_rel);
    });
}
KILN_GF_ALWAYS_INLINE bool use_asymmetric() noexcept {
    return g_asymmetric_state.load(std::memory_order_relaxed) == 2u;
}
inline void asymmetric_barrier() noexcept {
    ensure_asymmetric_init();
    if (use_asymmetric()) {
        (void)syscall(SYS_membarrier, MEMBARRIER_CMD_PRIVATE_EXPEDITED, 0);
    } else {
        std::atomic_thread_fence(std::memory_order_seq_cst);
    }
}
inline void force_symmetric() noexcept { g_asymmetric_state.store(1u, std::memory_order_seq_cst); }
#else
inline constexpr void ensure_asymmetric_init() noexcept {}
KILN_GF_ALWAYS_INLINE constexpr bool use_asymmetric() noexcept { return false; }
inline void asymmetric_barrier() noexcept { std::atomic_thread_fence(std::memory_order_seq_cst); }
inline void force_symmetric() noexcept {}
#endif

struct alignas(64) Slot {
    std::atomic<uint64_t> epoch{0};  // 0: outside every guard; else g_epoch as read when the outermost guard began
    std::atomic<bool> taken{true};
    Slot* next = nullptr;  // immutable once published in g_slots
    uint32_t depth = 0;    // owning thread only (nested dispatch on one thread keeps the outermost epoch)
};

std::atomic<Slot*> g_slots{nullptr};  // never freed: a thread that exits gives its slot back for reuse
std::atomic<uint64_t> g_epoch{1};
std::atomic<size_t> g_pending{0};    // retired objects not yet freed (hint read by guard exits)
std::atomic<uint64_t> g_max_tag{0};  // newest tag retired: a guard that began after it never holds anything back

struct Retired {
    uint64_t tag = 0;  // g_epoch before the increment that retired it
    std::shared_ptr<const void> obj;
};
struct RetireList {
    std::mutex mu;
    std::vector<Retired> items;
};
RetireList& retire_list() {
    static auto* list = new RetireList();  // process lifetime: guards may still run during static destruction
    return *list;
}

Slot* take_slot() noexcept {
    for (Slot* s = g_slots.load(std::memory_order_seq_cst); s; s = s->next) {
        bool expected = false;
        if (!s->taken.load(std::memory_order_relaxed) &&
            s->taken.compare_exchange_strong(expected, true, std::memory_order_acq_rel)) {
            s->depth = 0;
            return s;
        }
    }
    auto* s = new (std::nothrow) Slot();
    if (!s) return nullptr;
    Slot* head = g_slots.load(std::memory_order_seq_cst);
    do {
        s->next = head;
    } while (!g_slots.compare_exchange_weak(head, s, std::memory_order_seq_cst, std::memory_order_seq_cst));
    return s;
}

KILN_GF_NOINLINE Slot* init_my_slot_cold(Slot*& cached_ref, bool& failed_ref) noexcept {
    struct Cleanup {
        Slot** cached;
        bool* failed;
        Slot* slot;
        Cleanup(Slot** c, bool* f, Slot* s) noexcept : cached(c), failed(f), slot(s) {}
        ~Cleanup() {
            *cached = nullptr;
            *failed = true;  // route any post-teardown access to the locked fallback
            if (!slot) return;
            slot->depth = 0;
            slot->epoch.store(0, std::memory_order_seq_cst);
            slot->taken.store(false, std::memory_order_release);
        }
    };
    Slot* s = take_slot();
    if (!s) {
        failed_ref = true;
        return nullptr;
    }
    static thread_local Cleanup cleanup(&cached_ref, &failed_ref, s);
    cached_ref = s;
    return s;
}

inline Slot* my_slot() noexcept {
    // Trivially initialized TLS pointers: zero per-call TLS guard check on hot dispatch.
    static thread_local Slot* cached = nullptr;
    static thread_local bool failed = false;
    if (cached != nullptr) [[likely]] return cached;
    if (failed) [[unlikely]] return nullptr;
    return init_my_slot_cold(cached, failed);
}

uint64_t min_active_epoch() noexcept {
    uint64_t m = std::numeric_limits<uint64_t>::max();
    for (Slot* s = g_slots.load(std::memory_order_seq_cst); s; s = s->next) {
        const uint64_t e = s->epoch.load(std::memory_order_seq_cst);
        if (e != 0 && e < m) m = e;
    }
    return m;
}

// Frees every retired object no reader can still hold. Destruction (destroy_user) runs outside every lock.
void reclaim() {
    if (g_pending.load(std::memory_order_acquire) == 0) return;
    std::vector<Retired> dead;
    {
        RetireList& r = retire_list();
        std::lock_guard l(r.mu);
        if (r.items.empty()) return;
        if (use_asymmetric()) asymmetric_barrier();
        const uint64_t min_e = min_active_epoch();
        const auto split = std::partition(r.items.begin(), r.items.end(),
                                          [min_e](const Retired& x) { return x.tag >= min_e; });
        if (split == r.items.end()) return;
        dead.reserve(static_cast<size_t>(r.items.end() - split));
        for (auto it = split; it != r.items.end(); ++it) dead.push_back(std::move(*it));
        r.items.erase(split, r.items.end());
        g_pending.store(r.items.size(), std::memory_order_release);
    }
    dead.clear();
}

KILN_GF_NOINLINE void reclaim_cold(uint64_t entered) noexcept {
    if (entered > g_max_tag.load(std::memory_order_acquire)) return;
    if (std::uncaught_exceptions() != 0) return;
    try {
        reclaim();
    } catch (...) {
    }
}

// Called after the replacement was published (plan_raw / fake_raw stored), outside the caller's locks.
void retire(std::shared_ptr<const void> obj) {
    if (!obj) return;
    {
        RetireList& r = retire_list();
        std::lock_guard l(r.mu);
        const uint64_t tag = g_epoch.fetch_add(1, std::memory_order_seq_cst);
        if (tag > g_max_tag.load(std::memory_order_relaxed)) g_max_tag.store(tag, std::memory_order_release);
        try {
            r.items.push_back(Retired{tag, obj});
        } catch (...) {
            // Out of memory: a reader may still hold it, so it is kept for the life of the process instead.
            if (!new (std::nothrow) std::shared_ptr<const void>(obj)) std::terminate();
        }
        g_pending.store(r.items.size(), std::memory_order_seq_cst);
    }
    obj.reset();
    reclaim();
}

class ReadGuard {
public:
    // An explicit no-slot guard lets the portable observation tests exercise the real
    // fallback pin with no registered reader on the current thread.
    explicit ReadGuard(std::nullptr_t) noexcept : s_(nullptr) {}
    KILN_GF_ALWAYS_INLINE ReadGuard() noexcept : s_(my_slot()) {
        if (s_ && s_->depth++ == 0) {
            if (use_asymmetric()) [[likely]] {
                s_->epoch.store(g_epoch.load(std::memory_order_acquire), std::memory_order_relaxed);
                std::atomic_signal_fence(std::memory_order_seq_cst);
            } else {
                s_->epoch.store(g_epoch.load(std::memory_order_seq_cst), std::memory_order_seq_cst);
            }
        }
    }
    KILN_GF_ALWAYS_INLINE ~ReadGuard() noexcept {
        if (!s_ || --s_->depth != 0) return;
        const uint64_t entered = s_->epoch.load(std::memory_order_relaxed);
        if (use_asymmetric()) [[likely]] {
            s_->epoch.store(0, std::memory_order_release);
            std::atomic_signal_fence(std::memory_order_seq_cst);
            if (!unwinding_ && g_pending.load(std::memory_order_relaxed) != 0) [[unlikely]] {
                reclaim_cold(entered);
            }
        } else {
            s_->epoch.store(0, std::memory_order_seq_cst);
            if (!unwinding_ && g_pending.load(std::memory_order_seq_cst) != 0) [[unlikely]] {
                reclaim_cold(entered);
            }
        }
    }
    // An exception (C++ or, under /EHa, structured) may be unwinding through the guard: ~ReadGuard must not reclaim
    // (destroy_user would run inside the unwind). std::uncaught_exceptions() only counts C++ throws reliably, so the
    // dispatchers mark the stretch that runs foreign code (the original) and clear it once that code has returned.
    void mark_unwinding() noexcept { unwinding_ = true; }
    void clear_unwinding() noexcept { unwinding_ = false; }
    bool active() const noexcept { return s_ != nullptr; }
    ReadGuard(const ReadGuard&) = delete;
    ReadGuard& operator=(const ReadGuard&) = delete;

private:
    Slot* s_;
    bool unwinding_ = false;
};

}  // namespace ebr

}  // namespace

struct GameFunctionsCore::Impl {
    // 64-byte hot records: strictly read-mostly on call / dispatch / state / address / prepare_call.
    // Pointer-stable for the lifetime of GameFunctionsCore (allocated once as contiguous arrays).
    struct alignas(64) HotFunc {
        GameFunctionsCore* core = nullptr;
        std::atomic<const EntryPlan*> plan_raw{nullptr};
        std::atomic<const FakeRecord*> fake_raw{nullptr};
        std::atomic<uintptr_t> address_fast{0};
        mutable std::atomic<uint64_t> cap_cache{0};  // (epoch << 1) | bool_val
        std::atomic<KilnHandle> hook_handle{0};
        std::atomic<uint32_t> live_subs{0};
        uint32_t stable_id = 0;
        std::atomic<uint16_t> caller_slot{kNoCallerSlot};
        uint8_t modes = 0;
        uint8_t stack_args = 0;
        uint8_t thread = 0;     // KILN_GF_THREAD_ANY (0) when no on_thread check is needed
        uint8_t stability = 0;
        uint8_t side_ok = 0;    // precomputed side_matches(env.side, desc.side)
        uint8_t has_cap = 0;    // 1 when capability string is non-empty
    };
    // kiln-game-value: not a game value: the size of Kiln's own hot-path record, checked so it stays cache-line packed
    static_assert(sizeof(HotFunc) == 64);

    struct alignas(64) HotTap {
        GameFunctionsCore* core = nullptr;
        std::atomic<const TapPlan*> plan_raw{nullptr};
        std::atomic<uintptr_t> address_fast{0};
        mutable std::atomic<uint64_t> cap_cache{0};  // (epoch << 1) | bool_val
        uint64_t write_mask = 0;
        std::atomic<KilnHandle> hook_handle{0};
        std::atomic<uint32_t> live_subs{0};
        uint32_t func_idx = 0;
        uint32_t tap_idx = 0;
        std::atomic<uint16_t> caller_slot{kNoCallerSlot};
        uint8_t side_ok = 0;
        uint8_t has_cap = 0;
    };
    // kiln-game-value: not a game value: the size of Kiln's own hot-path record, checked so it stays cache-line packed
    static_assert(sizeof(HotTap) == 64);

    struct ColdTap {
        functions_schema::TapDesc desc{};
        std::string name;
        std::string symbol;
        std::string capability;
        uintptr_t address = 0;
        uintptr_t rva = 0;
        bool hooked = false;
        size_t patch_len = 0;
        std::atomic<uint64_t> fault_count{0};
        std::atomic<uint64_t> resolve_miss_epoch{0};  // feature_version at the last failed resolve (0: none)
        std::vector<std::shared_ptr<TapSubRecord>> subs;
        std::shared_ptr<const TapPlan> plan = std::make_shared<TapPlan>();
    };

    // One named call of the game (catalog "calls"). No entry of its own in the dispatch: a wrapper on it is a
    // kiln.hooks chain on that call.
    struct ColdCall {
        functions_schema::CallDesc desc{};
        uint32_t func_idx = 0;                                   // the function the call is in
        std::string name, display_name, symbol, capability;      // name "<function id>#<call>"; capability: its effective
        bool side_ok = false;
        uintptr_t address = 0;                                   // the call instruction (mu)
        uintptr_t rva = 0;                                       // (mu)
        struct Refused {
            KilnOwner owner = 0;
            std::string mod, why;
        };
        std::vector<Refused> refused;                            // refused wrappers of mods still there (mu)
    };
    static constexpr size_t kMaxRefusedPerCall = 16;

    struct ColdFunc {
        uint32_t call_offset = 0;
        uint32_t call_count = 0;
        uint32_t tap_offset = 0;
        uint32_t tap_count = 0;
        functions_schema::FuncDesc desc{};
        bool has_fp_args = true;
        bool has_fp_ret = true;
        std::string id;
        std::string display_name;
        std::string symbol;
        std::string capability;
        uintptr_t address = 0;
        uintptr_t rva = 0;
        bool hooked = false;
        bool wrapped = false;  // a wrapper's raw link was placed here: the detour stays, as a subscription's does (mu)
        std::atomic<bool> checked_entry{false};
        size_t patch_len = 0;
        std::atomic<uint64_t> fault_count{0};
        // feature_version at the last failed resolve (0: none). HotFunc is full, so the negative cache lives here.
        std::atomic<uint64_t> resolve_miss_epoch{0};
        // The mods whose use of this non-ADVANCED function is noted: every later call of theirs reads it without a lock.
        // Made with the first one (most functions have none); written under mu, a full table loses its oldest entry.
        std::unique_ptr<std::atomic<KilnOwner>[]> noted_store;
        std::atomic<std::atomic<KilnOwner>*> noted{nullptr};
        uint32_t noted_next = 0;
        std::vector<std::string> non_adv_users;  // under mu: mod owner names that used this non-ADVANCED function
        std::vector<std::shared_ptr<SubRecord>> subs;
        std::shared_ptr<const EntryPlan> plan = std::make_shared<EntryPlan>();
        std::shared_ptr<FakeRecord> fake;
    };

    // Per function. A host brings its mods in as owners of their own, so this is well above a usual mod list.
    static constexpr size_t kMaxNonAdvUsersPerFunc = 256;

    GameFunctionsCore* owner_core = nullptr;
    Env env;
    size_t num_funcs = 0;
    size_t num_taps = 0;
    std::unique_ptr<HotFunc[]> hot_funcs;
    std::unique_ptr<ColdFunc[]> cold_funcs;
    std::unique_ptr<HotTap[]> hot_taps;
    std::unique_ptr<ColdTap[]> cold_taps;

    // Flat O(1) LUT for the dominant dense stable_id range; sparse fallback for out-of-range test IDs.
    uint32_t lut_min_sid = 0;
    uint32_t lut_span = 0;
    std::unique_ptr<uint32_t[]> fast_idx;
    std::unordered_map<uint32_t, uint32_t> sparse_by_stable_id;

    // Per-thread single-writer call counts (hooks.json "calls").
    std::atomic<std::atomic<uint64_t>*> thread_call_counts[count_pool::kDirectSlots]{};
    std::atomic<std::atomic<uint64_t>*> overflow_call_counts{nullptr};
    std::mutex count_mu;
    std::vector<std::unique_ptr<std::atomic<uint64_t>[]>> owned_call_blocks;

    std::unordered_map<std::string, uint32_t> by_id;
    std::unordered_map<std::string, uint32_t> by_symbol;
    std::unordered_map<std::string, std::pair<uint32_t, uint32_t>> tap_by_symbol;

    std::mutex install_mu;  // lock order: install_mu < mu
    std::mutex mu;
    game_functions::NonAdvancedUseLog use_log;
    uint64_t next_handle = 1;
    uint64_t next_seq = 1;
    std::unordered_map<KilnHandle, HandleEntry> handles;
    std::unordered_map<KilnHandle, uint32_t> fake_handles;

    // wrap(): each is a kiln.hooks raw link the dispatch never sees. One vector for all functions: few, and two entries
    // can name one address. Under mu; added only under install_mu.
    struct Wrap {
        KilnHandle handle = 0;  // ours (unsubscribe)
        KilnHandle link = 0;    // kiln.hooks'
        KilnOwner owner = 0;
        uint32_t func_idx = 0;
        uint32_t call_idx = kNoIndex;  // wrap_call: the named call; `target` is then the call instruction
        uintptr_t target = 0;
        void* fn = nullptr;
        int32_t priority = 0;
        bool newest_first = false;
        std::string owner_name;
        std::string label;
    };
    std::vector<Wrap> wraps;
    // The named calls of every function, a function's own next to each other. Fixed after construction.
    std::vector<ColdCall> calls;
    std::unordered_map<std::string, uint32_t> call_by_name;

    uintptr_t ensure_call_resolved(uint32_t call_idx) {
        ColdCall& cc = calls[call_idx];
        {
            std::lock_guard l(mu);
            if (cc.address != 0) return cc.address;
        }
        uintptr_t addr = 0;
        if (!env.resolve_symbol || cc.symbol.empty() || !cc.side_ok || !env.resolve_symbol(env.ctx, cc.symbol, &addr) ||
            addr == 0)
            return 0;
        std::lock_guard l(mu);
        if (cc.address == 0) {
            cc.address = addr;
            cc.rva = compute_rva(addr, env.image_base, env.image_size);
        }
        return cc.address;
    }

    // Where a named call and its callee are, when a wrapper could be asked for; else why not. Outside every lock.
    std::string call_places(uint32_t call_idx, uintptr_t* site, uintptr_t* callee) {
        const ColdCall& cc = calls[call_idx];
        if (!cc.side_ok)
            return std::string("this call is not listed for the ") + (env.side == KILN_SIDE_SERVER ? "server" : "client");
        if (!cc.capability.empty() && env.feature_on && !env.feature_on(env.ctx, cc.capability))
            return "turned off on this build of the game (capability " + cc.capability + ")";
        if (!env.install_call || !env.remove_wrap) return "kiln.hooks is not available";
        *site = ensure_call_resolved(call_idx);
        if (*site == 0) return "the call was not found in this build of the game";
        // A pattern can fit a call of another function in a build it was not written on: that is never the named call.
        const std::string& around = cold_funcs[cc.func_idx].id;
        const uintptr_t inside = ensure_func_resolved(cc.func_idx);
        if (inside == 0) return around + ", the function the call is in, was not found in this build of the game";
        if (env.same_function && !env.same_function(env.ctx, inside, *site))
            return "the place found for the call is not inside " + around + " in this build of the game";
        const uint32_t to = find_func_idx(cc.desc.callee_id);
        if (to == kNoIndex) return "the function it calls is not in the catalog";
        *callee = ensure_func_resolved(to);
        if (*callee == 0) return cold_funcs[to].id + ", the function it calls, was not found in this build of the game";
        return {};
    }

    // Keeps the refusal for the report until it works or the mod goes. True when it is news (another reason counts).
    bool note_refused(uint32_t call_idx, KilnOwner owner, const std::string& who, const std::string& why) {
        std::lock_guard l(mu);
        if (!owner_is_alive(owner)) return false;  // under mu, which revoke_owner takes: no row outlives its mod
        auto& refused = calls[call_idx].refused;
        for (auto& r : refused)
            if (r.mod == who) {
                const bool news = r.why != why;
                r.owner = owner;
                r.why = why;
                return news;
            }
        if (refused.size() >= kMaxRefusedPerCall) return false;
        refused.push_back({owner, who, why});
        return true;
    }

    // The wrappers of one call in the order they run. Outside every lock.
    std::vector<Wrap> call_wraps(uint32_t call_idx) {
        std::vector<Wrap> rows;
        {
            std::lock_guard l(mu);
            for (const Wrap& w : wraps)
                if (w.call_idx == call_idx) rows.push_back(w);
        }
        if (rows.empty()) return rows;
        std::vector<KilnHandle> links;
        const bool known = env.call_order && env.call_order(env.ctx, rows.front().target, &links);
        if (!known) {
            std::sort(rows.begin(), rows.end(), [](const Wrap& a, const Wrap& b) {
                return a.priority != b.priority ? a.priority > b.priority : a.handle < b.handle;
            });
            return rows;
        }
        std::vector<Wrap> ordered;
        for (const KilnHandle link : links)
            for (const Wrap& w : rows)
                if (w.link == link) ordered.push_back(w);
        return ordered;
    }

    void fill_call_info(uint32_t call_idx, KilnGameCallPointInfo* out) {
        const ColdCall& cc = calls[call_idx];
        uintptr_t site = 0, callee = 0;
        std::string why = call_places(call_idx, &site, &callee);
        if (why.empty() && env.call_blocker) why = env.call_blocker(env.ctx, site, callee);
        const uint32_t to = find_func_idx(cc.desc.callee_id);
        const uint32_t count = static_cast<uint32_t>(call_wraps(call_idx).size());
        KilnGameCallPointInfo full{};
        // a caller built before 1.0 has no room for symbol: it gets what it knows and nothing past it
        full.size = out->size >= sizeof full ? static_cast<uint32_t>(sizeof full)
                                             : static_cast<uint32_t>(offsetof(KilnGameCallPointInfo, symbol));
        full.func_id = cold_funcs[cc.func_idx].desc.stable_id;
        full.call_index = call_idx - cold_funcs[cc.func_idx].call_offset;
        full.callee_id = cc.desc.callee_id;
        full.available = why.empty() ? 1u : 0u;
        full.wrappers = count;
        copy_field(full.name, cc.name);
        copy_field(full.display_name, cc.display_name);
        if (to != kNoIndex) copy_field(full.callee, cold_funcs[to].id);
        copy_field(full.reason, why);
        copy_field(full.symbol, cc.symbol);
        std::memcpy(out, &full, full.size);
    }

    // Host-admitted dynamic community functions (cold miss path only; never touches built-in HotFunc/LUT).
    std::atomic<uint32_t> dyn_count{0};
    uint64_t next_dyn_gen = 1;
    std::unordered_map<uint32_t, std::shared_ptr<DynamicEntry>> dyn_by_stable;
    std::unordered_map<std::string, std::shared_ptr<DynamicEntry>> dyn_by_id;
    std::vector<std::shared_ptr<DynamicEntry>> dyn_list;
    std::unordered_map<uint32_t, std::string> dyn_id_history;

    static uint32_t compute_dynamic_state(const DynamicEntry& e, uint32_t summary_state, bool provider_alive) noexcept {
        if (!provider_alive || e.retired.load(std::memory_order_acquire) || e.frozen.load(std::memory_order_acquire) ||
            !e.side_ok) {
            return KILN_GF_STATE_UNAVAILABLE;
        }
        return summary_state;
    }

    static void fill_dynamic_info_snapshot(const DynamicEntry& e, uint32_t summary_state, uint32_t sub_cnt,
                                           uint32_t ov_cnt, uint32_t conf_cnt, bool provider_alive,
                                           KilnGameFuncInfo* out) noexcept {
        std::memset(out, 0, sizeof(KilnGameFuncInfo));
        out->size = sizeof(KilnGameFuncInfo);
        out->stable_id = e.stable_id;
        out->side = e.side;
        out->thread = e.thread;
        out->stability = KILN_GF_STABILITY_ADVANCED;
        out->modes = e.modes;
        out->tap_count = 0;
        const uint32_t st = compute_dynamic_state(e, summary_state, provider_alive);
        const bool avail = (st == KILN_GF_STATE_RESOLVED || st == KILN_GF_STATE_HOOKED);
        out->state = st;
        out->subscriber_count = sub_cnt;
        out->override_count = ov_cnt;
        out->conflict_count = avail ? conf_cnt : 0u;
        uint32_t info_flags = KILN_GF_INFO_DYNAMIC;
        if ((e.dyn_flags & KILN_GF_DYN_NATIVE_CALLABLE) != 0) info_flags |= KILN_GF_INFO_NATIVE_CALLABLE;
        if (e.id.size() >= sizeof(out->id)) {
            info_flags |= KILN_GF_INFO_ID_OMITTED;
            out->id[0] = '\0';
        } else {
            copy_field(out->id, e.id);
        }
        out->flags = info_flags;
        out->address = 0;
        out->rva = 0;
        out->symbol[0] = '\0';
        out->capability[0] = '\0';
        copy_field(out->display_name, e.display_name);
    }

    KILN_GF_NOINLINE uint32_t dyn_state_slow(uint32_t stable_id) const noexcept {
        std::shared_ptr<DynamicEntry> entry;
        {
            std::lock_guard l(const_cast<std::mutex&>(mu));
            const auto it = dyn_by_stable.find(stable_id);
            if (it == dyn_by_stable.end()) return KILN_GF_STATE_UNRESOLVED;
            entry = it->second;
        }
        bool alive = false;
        try {
            alive = owner_is_alive(entry->provider_owner);
        } catch (...) {
            return KILN_GF_STATE_UNAVAILABLE;
        }
        return compute_dynamic_state(*entry, entry->state_fast.load(std::memory_order_acquire), alive);
    }

    // Disables a faulting (or invalid-reply) native subscriber on a dynamic entry together with its owner's other
    // native subscriptions on the same entry (when owner != 0), notifies host on_unsub, logs fault, and fires
    // on_disabled outside every lock before dropping SubRecords (destroy_user).
    void disable_dynamic_faulted(const std::shared_ptr<DynamicEntry>& entry, KilnOwner sub_owner, KilnHandle handle,
                                 std::string_view where) noexcept {
        if (!entry) return;
        struct Disabled {
            KilnGameFuncDisabledFn fn;
            KilnHandle handle;
            void* user;
            std::shared_ptr<SubRecord> keep;
        };
        std::vector<Disabled> notify;
        std::vector<KilnHandle> removed_handles;
        std::vector<std::shared_ptr<SubRecord>> dropped;
        std::string label;
        std::string owner_label;
        uint32_t removed = 0;
        try {
            auto hit = [&](KilnHandle h, KilnOwner o) noexcept {
                return h == handle || (sub_owner != 0 && o == sub_owner);
            };
            {
                std::lock_guard l(mu);
                for (auto it = entry->native_subs.begin(); it != entry->native_subs.end();) {
                    auto& s = *it;
                    if (hit(s->handle, s->owner)) {
                        s->active.store(false, std::memory_order_release);
                        if (s->handle == handle) {
                            s->faulted.store(true, std::memory_order_release);
                            label = s->label;
                            owner_label = s->owner_name;
                        }
                        handles.erase(s->handle);
                        removed_handles.push_back(s->handle);
                        if (s->on_disabled) notify.push_back(Disabled{s->on_disabled, s->handle, s->user, s});
                        dropped.push_back(std::move(s));
                        it = entry->native_subs.erase(it);
                        ++removed;
                    } else {
                        ++it;
                    }
                }
            }
            if (removed == 0) return;
            entry->fault_count.fetch_add(1, std::memory_order_relaxed);
            if (entry->on_unsub && !entry->retired.load(std::memory_order_acquire)) {
                for (KilnHandle h : removed_handles) {
                    try {
                        entry->on_unsub(entry->host_ctx, entry->generation, h);
                    } catch (...) {
                    }
                }
            }
            if (env.notify_changed) {
                try {
                    env.notify_changed(env.ctx);
                } catch (...) {
                }
            }
            if (env.report_fault) {
                try {
                    GameFunctionFault f;
                    f.func_id = entry->id;
                    f.where = where;
                    f.owner = sub_owner;
                    f.owner_name = owner_label;
                    f.label = label;
                    f.handle = handle;
                    f.also_disabled = removed - 1;
                    env.report_fault(env.ctx, f);
                } catch (...) {
                }
            }
            for (const Disabled& d : notify) {
                try {
                    d.fn(d.handle, d.user);
                } catch (...) {
                }
            }
            // Release notify (which pins SubRecords until on_disabled completes) and dropped outside mu.
            notify.clear();
            dropped.clear();
        } catch (...) {
        }
    }

    KILN_GF_NOINLINE uint32_t find_func_idx_slow(uint32_t stable_id) const noexcept {
        if (!sparse_by_stable_id.empty()) {
            const auto it = sparse_by_stable_id.find(stable_id);
            if (it != sparse_by_stable_id.end()) return it->second;
        }
        return kNoIndex;
    }

    KILN_GF_ALWAYS_INLINE uint32_t find_func_idx(uint32_t stable_id) const noexcept {
        const uint32_t off = stable_id - lut_min_sid;
        if (off < lut_span) [[likely]] {
            const uint32_t idx = fast_idx[off];
            if (idx != kNoIndex) [[likely]] return idx;
        }
        return find_func_idx_slow(stable_id);
    }

    KILN_GF_NOINLINE void count_call_slow(size_t ts, uint32_t idx) noexcept {
        if (idx >= num_funcs) return;
        std::lock_guard l(count_mu);
        if (ts < count_pool::kDirectSlots) {
            std::atomic<uint64_t>* arr = thread_call_counts[ts].load(std::memory_order_relaxed);
            if (!arr) {
                try {
                    auto blk = std::make_unique<std::atomic<uint64_t>[]>(num_funcs);
                    for (size_t i = 0; i < num_funcs; ++i) blk[i].store(0, std::memory_order_relaxed);
                    arr = blk.get();
                    owned_call_blocks.push_back(std::move(blk));
                    thread_call_counts[ts].store(arr, std::memory_order_release);
                } catch (...) {
                    return;
                }
            }
            arr[idx].store(arr[idx].load(std::memory_order_relaxed) + 1, std::memory_order_relaxed);
        } else {
            std::atomic<uint64_t>* arr = overflow_call_counts.load(std::memory_order_relaxed);
            if (!arr) {
                try {
                    auto blk = std::make_unique<std::atomic<uint64_t>[]>(num_funcs);
                    for (size_t i = 0; i < num_funcs; ++i) blk[i].store(0, std::memory_order_relaxed);
                    arr = blk.get();
                    owned_call_blocks.push_back(std::move(blk));
                    overflow_call_counts.store(arr, std::memory_order_release);
                } catch (...) {
                    return;
                }
            }
            arr[idx].fetch_add(1, std::memory_order_relaxed);
        }
    }

    inline void count_call(uint32_t idx) noexcept {
        const size_t ts = count_pool::thread_slot();
        if (ts < count_pool::kDirectSlots) [[likely]] {
            std::atomic<uint64_t>* arr = thread_call_counts[ts].load(std::memory_order_acquire);
            if (arr != nullptr) [[likely]] {
                arr[idx].store(arr[idx].load(std::memory_order_relaxed) + 1, std::memory_order_relaxed);
                return;
            }
        }
        count_call_slow(ts, idx);
    }

    uint64_t calls_of(uint32_t idx) const noexcept {
        if (idx >= num_funcs) return 0;
        uint64_t n = 0;
        for (size_t s = 0; s < count_pool::kDirectSlots; ++s) {
            const std::atomic<uint64_t>* arr = thread_call_counts[s].load(std::memory_order_acquire);
            if (arr) n += arr[idx].load(std::memory_order_relaxed);
        }
        if (const std::atomic<uint64_t>* ov = overflow_call_counts.load(std::memory_order_acquire)) {
            n += ov[idx].load(std::memory_order_relaxed);
        }
        return n;
    }

    // ---- Static trampolines installed into kiln.hooks (receive HotFunc* / HotTap* directly) ----

    KILN_GF_NOINLINE uintptr_t resolve_live_caller_slow(const HotFunc& hf, const KilnCallFrame* frame) const {
        const uint16_t slot = hf.caller_slot.load(std::memory_order_acquire);
        if (slot != kNoCallerSlot && env.caller_at_slot) {
            return env.caller_at_slot(env.ctx, slot);
        }
        if (env.caller_of) {
            const KilnHandle link = frame->slot ? frame->slot : hf.hook_handle.load(std::memory_order_acquire);
            if (link) return env.caller_of(env.ctx, link);
        }
        return 0;
    }

    KILN_GF_NOINLINE uintptr_t resolve_live_tap_caller_slow(const HotTap& ht) const {
        const uint16_t slot = ht.caller_slot.load(std::memory_order_acquire);
        if (slot != kNoCallerSlot && env.caller_at_slot) {
            return env.caller_at_slot(env.ctx, slot);
        }
        if (env.caller_of) {
            const KilnHandle link = ht.hook_handle.load(std::memory_order_acquire);
            if (link) return env.caller_of(env.ctx, link);
        }
        return 0;
    }

    static uintptr_t KILN_CALL entry_trampoline(KilnCallFrame* frame, void* user) {
        auto* hf = static_cast<HotFunc*>(user);
        if (!hf || !hf->core || !frame) return KILN_TYPED_CONTINUE;
        if (hf->live_subs.load(std::memory_order_relaxed) == 0 &&
            hf->fake_raw.load(std::memory_order_relaxed) == nullptr) [[unlikely]] {
            return KILN_TYPED_CONTINUE;
        }
        auto* impl = hf->core->impl_.get();
        const uint32_t func_idx = static_cast<uint32_t>(hf - impl->hot_funcs.get());
        return impl->dispatch_entry_live(func_idx, *hf, frame);
    }

    static void KILN_CALL tap_trampoline(KilnRegisters* regs, void* user) {
        auto* ht = static_cast<HotTap*>(user);
        if (!ht || !ht->core || !regs) return;
        if (ht->live_subs.load(std::memory_order_relaxed) == 0) [[unlikely]] return;
        auto* impl = ht->core->impl_.get();
        impl->dispatch_tap_live(*ht, static_cast<uint32_t>(ht - impl->hot_taps.get()), regs);
    }

    // ---- Owner / capability helpers ----

    inline OwnerAccess check_owner_access(KilnOwner o) const {
        if (o == 0) return {true, false};
        if (env.owner_access) return env.owner_access(env.ctx, o);
        const bool alive = !env.owner_alive || env.owner_alive(env.ctx, o);
        if (!alive) return {false, false};
        const bool adv = env.owner_is_advanced_mod && env.owner_is_advanced_mod(env.ctx, o);
        return {true, adv};
    }

    bool owner_is_alive(KilnOwner o) const {
        if (o == 0) return true;
        if (env.owner_access) return env.owner_access(env.ctx, o).alive;
        return !env.owner_alive || env.owner_alive(env.ctx, o);
    }

    bool owner_is_adv_mod(KilnOwner o) const {
        if (o == 0) return false;
        if (env.owner_access) return env.owner_access(env.ctx, o).advanced_mod;
        return env.owner_is_advanced_mod && env.owner_is_advanced_mod(env.ctx, o);
    }

    void alias_link(KilnHandle link, KilnOwner o) const {
        if (!env.add_link_alias || !env.owner_name || link == 0 || o == 0 || owner_is_adv_mod(o) || !owner_is_alive(o))
            return;
        if (env.owner_may_alias && !env.owner_may_alias(env.ctx, o)) return;
        const std::string n = env.owner_name(env.ctx, o);
        if (!n.empty()) env.add_link_alias(env.ctx, link, n);
    }

    std::string name_of_owner(KilnOwner o) const {
        if (env.owner_name) {
            std::string n = env.owner_name(env.ctx, o);
            if (!n.empty()) return n;
        }
        return o == 0 ? std::string("kiln") : ("owner:" + std::to_string(o));
    }

    static bool mod_use_noted(const ColdFunc& cf, KilnOwner owner) noexcept {
        const std::atomic<KilnOwner>* noted = cf.noted.load(std::memory_order_acquire);
        if (!noted) return false;
        for (size_t i = 0; i < kMaxNonAdvUsersPerFunc; ++i) {
            const KilnOwner o = noted[i].load(std::memory_order_relaxed);
            if (o == owner) return true;
            if (o == 0) return false;
        }
        return false;
    }

    KILN_GF_NOINLINE void note_mod_use_slow(uint32_t func_idx, KilnOwner owner, std::string_view known_name,
                                            bool notify_hooks) noexcept {
        try {
            ColdFunc& cf = cold_funcs[func_idx];
            if (cf.desc.stability == KILN_GF_STABILITY_ADVANCED) return;
            const std::string owner_label =
                known_name.empty() ? name_of_owner(owner) : std::string(known_name);
            using Notice = game_functions::NonAdvancedUseLog::Notice;
            Notice notice = Notice::Repeat;
            {
                std::lock_guard l(mu);
                if (!owner_is_alive(owner)) return;  // a call begun before retirement must not reopen the count
                const bool seen =
                    std::find(cf.non_adv_users.begin(), cf.non_adv_users.end(), owner_label) != cf.non_adv_users.end();
                if (seen || cf.non_adv_users.size() < kMaxNonAdvUsersPerFunc) {
                    if (!seen) cf.non_adv_users.push_back(owner_label);
                    notice = use_log.note(owner, owner_label, func_idx);
                }
                if (owner != 0 && !mod_use_noted(cf, owner)) {
                    if (!cf.noted_store) {
                        cf.noted_store.reset(new (std::nothrow) std::atomic<KilnOwner>[kMaxNonAdvUsersPerFunc]{});
                        cf.noted.store(cf.noted_store.get(), std::memory_order_release);
                    }
                    if (cf.noted_store)
                        cf.noted_store[cf.noted_next++ % kMaxNonAdvUsersPerFunc].store(owner, std::memory_order_relaxed);
                }
            }
            if (notice != Notice::Repeat) {
                if (notice == Notice::Individual && env.report_non_advanced_use) {
                    env.report_non_advanced_use(env.ctx, owner, owner_label, cf.id, cf.desc.stability);
                }
                if (notify_hooks && env.notify_changed) {
                    env.notify_changed(env.ctx);
                }
            }
        } catch (...) {
        }
    }

    inline void note_mod_use_hot(uint32_t func_idx, KilnOwner owner) noexcept {
        if (owner != 0 && mod_use_noted(cold_funcs[func_idx], owner)) [[likely]] return;
        note_mod_use_slow(func_idx, owner, std::string_view{}, true);
    }

    KILN_GF_NOINLINE bool func_capability_miss(uint32_t func_idx, uint64_t g, uint64_t packed) const noexcept {
        bool val = false;
        try {
            val = env.feature_on(env.ctx, cold_funcs[func_idx].capability);
        } catch (...) {
            return false;
        }
        if (g != 0 && (g >> 63) == 0) {
            const uint64_t next = (g << 1) | (val ? 1ull : 0ull);
            uint64_t cur = packed;
            while ((cur >> 1) < g &&
                   !hot_funcs[func_idx].cap_cache.compare_exchange_weak(cur, next, std::memory_order_release,
                                                                        std::memory_order_relaxed)) {
            }
        }
        return val;
    }

    KILN_GF_ALWAYS_INLINE bool func_capability_enabled(uint32_t func_idx) const noexcept {
        const HotFunc& hf = hot_funcs[func_idx];
        if (!hf.has_cap) [[likely]] return true;
        if (!env.feature_on) return true;
        if (env.feature_version) [[likely]] {
            const uint64_t g = env.feature_version(env.ctx);
            const uint64_t packed = hf.cap_cache.load(std::memory_order_acquire);
            if (g != 0 && (packed >> 1) == g) [[likely]] {
                return (packed & 1ull) != 0;
            }
            return func_capability_miss(func_idx, g, packed);
        }
        return func_capability_miss(func_idx, 0, 0);
    }

    KILN_GF_NOINLINE bool tap_capability_miss(uint32_t flat_tap_idx, uint64_t g, uint64_t packed) const noexcept {
        bool val = false;
        try {
            val = env.feature_on(env.ctx, cold_taps[flat_tap_idx].capability);
        } catch (...) {
            return false;
        }
        if (g != 0 && (g >> 63) == 0) {
            const uint64_t next = (g << 1) | (val ? 1ull : 0ull);
            uint64_t cur = packed;
            while ((cur >> 1) < g &&
                   !hot_taps[flat_tap_idx].cap_cache.compare_exchange_weak(cur, next, std::memory_order_release,
                                                                           std::memory_order_relaxed)) {
            }
        }
        return val;
    }

    KILN_GF_ALWAYS_INLINE bool tap_capability_enabled(uint32_t flat_tap_idx) const noexcept {
        const HotTap& ht = hot_taps[flat_tap_idx];
        if (!ht.has_cap) [[likely]] return true;
        if (!env.feature_on) return true;
        if (env.feature_version) [[likely]] {
            const uint64_t g = env.feature_version(env.ctx);
            const uint64_t packed = ht.cap_cache.load(std::memory_order_acquire);
            if (g != 0 && (packed >> 1) == g) [[likely]] {
                return (packed & 1ull) != 0;
            }
            return tap_capability_miss(flat_tap_idx, g, packed);
        }
        return tap_capability_miss(flat_tap_idx, 0, 0);
    }

    // ---- Plan builders ----

    static void compute_fp_shape(const functions_schema::FuncDesc& desc, const KilnSig* sig, bool& has_fp_args,
                                 bool& has_fp_ret) noexcept {
        if (!sig) {
            has_fp_args = true;
            has_fp_ret = true;
            return;
        }
        has_fp_ret = (sig->ret_kind == KILN_SIG_F32 || sig->ret_kind == KILN_SIG_F64 ||
                      sig->ret_kind > KILN_SIG_STRUCT);
        has_fp_args = false;
        const uint32_t max_reg_args = (sig->sret || desc.sret) ? 3u : 4u;
        const uint32_t check_n = std::min<uint32_t>(sig->argc, max_reg_args);
        if (check_n > 0 && !sig->args) {
            has_fp_args = true;
            return;
        }
        for (uint32_t i = 0; i < check_n; ++i) {
            const uint32_t k = sig->args[i].kind;
            if (k == KILN_SIG_F32 || k == KILN_SIG_F64 || k > KILN_SIG_BYVAL) {
                has_fp_args = true;
                return;
            }
        }
    }

    static std::shared_ptr<const EntryPlan> build_entry_plan(const ColdFunc& cf,
                                                             const std::vector<std::shared_ptr<SubRecord>>& subs) {
        std::vector<std::shared_ptr<SubRecord>> before, after, overrides, observe;
        int32_t min_p = std::numeric_limits<int32_t>::max();
        bool needs_caller = false;
        for (const auto& s : subs) {
            if (!s->active.load(std::memory_order_acquire)) continue;
            if (s->priority < min_p) min_p = s->priority;
            if (s->needs_caller) needs_caller = true;
            switch (s->phase) {
                case KILN_GF_PHASE_BEFORE: before.push_back(s); break;
                case KILN_GF_PHASE_OVERRIDE: overrides.push_back(s); break;
                case KILN_GF_PHASE_AFTER: after.push_back(s); break;
                case KILN_GF_PHASE_OBSERVE: observe.push_back(s); break;
                default: break;
            }
        }
        std::sort(before.begin(), before.end(), [](const auto& a, const auto& b) { return chain_outer(*a, *b); });
        std::sort(overrides.begin(), overrides.end(), [](const auto& a, const auto& b) {
            return a->seq < b->seq;
        });
        std::sort(after.begin(), after.end(), [](const auto& a, const auto& b) { return chain_outer(*b, *a); });
        std::sort(observe.begin(), observe.end(), [](const auto& a, const auto& b) { return chain_outer(*a, *b); });

        auto p = std::make_shared<EntryPlan>();
        p->needs_caller = needs_caller;
        p->has_fp_args = cf.has_fp_args;
        p->has_fp_ret = cf.has_fp_ret;
        p->before_n = static_cast<uint32_t>(before.size());
        p->after_n = static_cast<uint32_t>(after.size());
        p->override_n = static_cast<uint32_t>(overrides.size());
        p->observe_n = static_cast<uint32_t>(observe.size());
        p->total_n = p->before_n + p->after_n + p->override_n + p->observe_n;
        p->min_priority = min_p;

        if (p->total_n == 0) {
            p->kind = PlanKind::Empty;
        } else if (p->override_n == 0 && p->observe_n == 0) {
            if (p->before_n > 0 && p->after_n == 0) p->kind = PlanKind::BeforeOnly;
            else if (p->before_n > 0 && p->after_n > 0) p->kind = PlanKind::BeforeAfterOnly;
            else p->kind = PlanKind::AfterOnly;
        } else if (p->before_n == 0 && p->after_n == 0 && p->override_n == 0 && p->observe_n > 0) {
            p->kind = PlanKind::ObserveOnly;
        } else {
            p->kind = PlanKind::General;
        }

        if (p->total_n > 0) {
            p->subs = std::make_unique<HotSub[]>(p->total_n);
            p->meta = std::make_unique<SubMeta[]>(p->total_n);
            p->keep.reserve(p->total_n);
            uint32_t dst = 0;
            auto append = [&](const std::vector<std::shared_ptr<SubRecord>>& vec) {
                for (const auto& s : vec) {
                    p->subs[dst] = HotSub{s->fn, s->user, s->account, s->handle};
                    p->meta[dst] = SubMeta{s->owner, s->seq, s.get(), s->priority, s->boundary, s->catalog};
                    p->keep.push_back(s);
                    ++dst;
                }
            };
            append(before);
            append(after);
            append(overrides);
            append(observe);
            for (const auto& s : observe)
                if (s->catalog) p->projections.push_back(s.get());
            std::sort(p->projections.begin(), p->projections.end(),
                      [](auto a, auto b) { return a->handle < b->handle; });
        }
        return p;
    }

    static std::shared_ptr<const TapPlan> build_tap_plan(const std::vector<std::shared_ptr<TapSubRecord>>& subs) {
        std::vector<std::shared_ptr<TapSubRecord>> active;
        active.reserve(subs.size());
        bool needs_caller = false;
        for (const auto& s : subs) {
            if (s->active.load(std::memory_order_acquire)) {
                if (s->needs_caller) needs_caller = true;
                active.push_back(s);
            }
        }
        std::sort(active.begin(), active.end(), [](const auto& a, const auto& b) {
            return a->priority != b->priority ? a->priority > b->priority : a->seq < b->seq;
        });

        auto p = std::make_shared<TapPlan>();
        p->count = static_cast<uint32_t>(active.size());
        p->needs_caller = needs_caller;
        if (p->count > 0) {
            p->subs = std::make_unique<HotTapSub[]>(p->count);
            p->meta = std::make_unique<TapSubMeta[]>(p->count);
            p->keep.reserve(p->count);
            for (uint32_t i = 0; i < p->count; ++i) {
                const auto& s = active[i];
                p->subs[i] = HotTapSub{s->fn, s->user, s->account, s->mode, s->hot_flags};
                p->meta[i] = TapSubMeta{s->handle, s->owner, s.get()};
                p->keep.push_back(s);
            }
        }
        return p;
    }

    static void publish_entry_plan(HotFunc& hf, ColdFunc& cf, std::shared_ptr<const EntryPlan>& old_out,
                                   bool deactivated = false) {
        auto np = build_entry_plan(cf, cf.subs);
        if (deactivated && cf.plan) cf.plan->any_disabled.store(1, std::memory_order_release);
        old_out = std::move(cf.plan);
        cf.plan = std::move(np);
        hf.plan_raw.store(cf.plan.get(), std::memory_order_seq_cst);
        hf.live_subs.store(cf.plan->total_n, std::memory_order_release);
    }

    static void publish_tap_plan(HotTap& ht, ColdTap& ct, std::shared_ptr<const TapPlan>& old_out,
                                 bool deactivated = false) {
        auto np = build_tap_plan(ct.subs);
        if (deactivated && ct.plan) ct.plan->any_disabled.store(1, std::memory_order_release);
        old_out = std::move(ct.plan);
        ct.plan = std::move(np);
        ht.plan_raw.store(ct.plan.get(), std::memory_order_seq_cst);
        ht.live_subs.store(ct.plan->count, std::memory_order_release);
    }

    uint32_t compute_func_state(uint32_t func_idx, bool cap_on) const noexcept {
        const HotFunc& hf = hot_funcs[func_idx];
        const ColdFunc& cf = cold_funcs[func_idx];
        if (!hf.side_ok) return KILN_GF_STATE_UNAVAILABLE;
        if (cf.hooked) return KILN_GF_STATE_HOOKED;
        if (!cap_on) return KILN_GF_STATE_UNAVAILABLE;
        if (cf.address != 0) return KILN_GF_STATE_RESOLVED;
        return KILN_GF_STATE_UNRESOLVED;
    }

    uint32_t compute_tap_state(uint32_t flat_tap_idx, bool cap_on) const noexcept {
        const HotTap& ht = hot_taps[flat_tap_idx];
        const ColdTap& ct = cold_taps[flat_tap_idx];
        if (!ht.side_ok) return KILN_GF_STATE_UNAVAILABLE;
        if (ct.hooked) return KILN_GF_STATE_HOOKED;
        if (!cap_on) return KILN_GF_STATE_UNAVAILABLE;
        if (ct.address != 0) return KILN_GF_STATE_RESOLVED;
        return KILN_GF_STATE_UNRESOLVED;
    }

    uint32_t func_state_fast(uint32_t func_idx) const {
        const HotFunc& hf = hot_funcs[func_idx];
        if (!hf.side_ok) return KILN_GF_STATE_UNAVAILABLE;
        if (hf.hook_handle.load(std::memory_order_acquire) != 0) return KILN_GF_STATE_HOOKED;
        if (!func_capability_enabled(func_idx)) return KILN_GF_STATE_UNAVAILABLE;
        return hf.address_fast.load(std::memory_order_acquire) != 0 ? KILN_GF_STATE_RESOLVED : KILN_GF_STATE_UNRESOLVED;
    }

    uint32_t tap_state_fast(uint32_t flat_tap_idx) const {
        const HotTap& ht = hot_taps[flat_tap_idx];
        if (!ht.side_ok) return KILN_GF_STATE_UNAVAILABLE;
        if (ht.hook_handle.load(std::memory_order_acquire) != 0) return KILN_GF_STATE_HOOKED;
        if (!tap_capability_enabled(flat_tap_idx)) return KILN_GF_STATE_UNAVAILABLE;
        return ht.address_fast.load(std::memory_order_acquire) != 0 ? KILN_GF_STATE_RESOLVED : KILN_GF_STATE_UNRESOLVED;
    }

    void fill_func_info(uint32_t idx, KilnGameFuncInfo* out) {
        const HotFunc& hf = hot_funcs[idx];
        const ColdFunc& cf = cold_funcs[idx];
        std::memset(out, 0, sizeof(KilnGameFuncInfo));
        out->size = sizeof(KilnGameFuncInfo);
        out->stable_id = cf.desc.stable_id;
        out->side = cf.desc.side;
        out->thread = cf.desc.thread;
        out->stability = cf.desc.stability;
        out->modes = cf.desc.modes;
        out->tap_count = cf.tap_count;
        const uintptr_t addr = hf.address_fast.load(std::memory_order_acquire);
        out->state = func_state_fast(idx);
        {
            ebr::ReadGuard guard;
            std::shared_ptr<const EntryPlan> pinned;
            const EntryPlan* plan = nullptr;
            if (guard.active()) {
                plan = hf.plan_raw.load(ebr::kGuardedLoad);
            } else {
                std::lock_guard l(mu);
                pinned = cf.plan;
                plan = pinned.get();
            }
            const uint32_t ov_cnt = plan->override_n;
            out->subscriber_count = plan->total_n;
            out->override_count = ov_cnt;
            out->conflict_count = ov_cnt >= 2 ? 1u : 0u;
        }
        out->address = addr;
        out->rva = addr != 0 ? compute_rva(addr, env.image_base, env.image_size) : 0;
        copy_field(out->id, cf.id);
        copy_field(out->symbol, cf.symbol);
        copy_field(out->capability, cf.capability);
        copy_field(out->display_name, cf.display_name);
    }

    void fill_tap_info(uint32_t func_idx, uint32_t tap_idx, KilnGameFuncTapInfo* out) {
        const ColdFunc& cf = cold_funcs[func_idx];
        const uint32_t flat = cf.tap_offset + tap_idx;
        const ColdTap& ct = cold_taps[flat];
        const bool cap_on = tap_capability_enabled(flat);
        std::memset(out, 0, sizeof(KilnGameFuncTapInfo));
        out->size = sizeof(KilnGameFuncTapInfo);
        out->func_id = cf.desc.stable_id;
        out->tap_index = tap_idx;
        out->mode = ct.desc.mode;
        out->checked = ct.desc.checked ? 1u : 0u;
        out->read_mask = ct.desc.read_mask;
        out->write_mask = ct.desc.write_mask;
        {
            std::lock_guard l(mu);
            out->state = compute_tap_state(flat, cap_on);
            uint32_t sub_cnt = 0;
            for (const auto& s : ct.subs) {
                if (s->active.load(std::memory_order_acquire)) ++sub_cnt;
            }
            out->subscriber_count = sub_cnt;
            out->address = ct.address;
            out->rva = ct.rva;
        }
        copy_field(out->name, ct.name);
        copy_field(out->symbol, ct.symbol);
        copy_field(out->capability, ct.capability);
    }

    // The epoch the negative resolve cache is keyed on: sigdb bumps feature_version on every change to its symbols
    // (load, fragments, holds), so a symbol that did not resolve at epoch g cannot resolve until the epoch moves. 0 (no
    // feature_version, as in most tests) disables the cache.
    uint64_t resolve_epoch() const noexcept {
        if (!env.feature_version) return 0;
        try {
            return env.feature_version(env.ctx);
        } catch (...) {
            return 0;
        }
    }

    // A call() to a function whose symbol is missing used to take mu and look the symbol up (a std::string and a map
    // find in sigdb) on every call; the miss is now remembered per epoch, so that path stays lock-free.
    uintptr_t ensure_func_resolved(uint32_t func_idx) {
        HotFunc& hf = hot_funcs[func_idx];
        if (const uintptr_t a = hf.address_fast.load(std::memory_order_acquire)) return a;
        ColdFunc& cf = cold_funcs[func_idx];
        const uint64_t g = resolve_epoch();
        if (g != 0 && cf.resolve_miss_epoch.load(std::memory_order_acquire) == g) return 0;
        {
            std::lock_guard l(mu);
            if (cf.address != 0) return cf.address;
        }
        uintptr_t addr = 0;
        if (!env.resolve_symbol || cf.symbol.empty() || !hf.side_ok || !env.resolve_symbol(env.ctx, cf.symbol, &addr) ||
            addr == 0) {
            if (g != 0) cf.resolve_miss_epoch.store(g, std::memory_order_release);
            return 0;
        }
        std::lock_guard l(mu);
        if (cf.address == 0) {
            cf.address = addr;
            cf.rva = compute_rva(addr, env.image_base, env.image_size);
            hf.address_fast.store(addr, std::memory_order_release);
        }
        return cf.address;
    }

    uintptr_t ensure_tap_resolved(uint32_t func_idx, uint32_t tap_idx) {
        const ColdFunc& cf = cold_funcs[func_idx];
        const uint32_t flat = cf.tap_offset + tap_idx;
        HotTap& ht = hot_taps[flat];
        if (const uintptr_t a = ht.address_fast.load(std::memory_order_acquire)) return a;
        ColdTap& ct = cold_taps[flat];
        const uint64_t g = resolve_epoch();
        if (g != 0 && ct.resolve_miss_epoch.load(std::memory_order_acquire) == g) return 0;
        {
            std::lock_guard l(mu);
            if (ct.address != 0) return ct.address;
        }
        uintptr_t addr = 0;
        if (!env.resolve_symbol || ct.symbol.empty() || !ht.side_ok || !env.resolve_symbol(env.ctx, ct.symbol, &addr) ||
            addr == 0) {
            if (g != 0) ct.resolve_miss_epoch.store(g, std::memory_order_release);
            return 0;
        }
        std::lock_guard l(mu);
        if (ct.address == 0) {
            ct.address = addr;
            ct.rva = compute_rva(addr, env.image_base, env.image_size);
            ht.address_fast.store(addr, std::memory_order_release);
        }
        return ct.address;
    }

    void disable_faulted(uint32_t func_idx, KilnOwner owner, KilnHandle handle, std::string_view where) {
        HotFunc& hf = hot_funcs[func_idx];
        ColdFunc& cf = cold_funcs[func_idx];
        auto hit = [owner, handle](KilnHandle h, KilnOwner o) { return h == handle || (owner != 0 && o == owner); };

        std::vector<std::shared_ptr<SubRecord>> keep;
        std::shared_ptr<const EntryPlan> new_plan;
        struct TapChange {
            uint32_t flat_idx = 0;
            std::vector<std::shared_ptr<TapSubRecord>> keep;
            std::shared_ptr<const TapPlan> new_plan;
            std::shared_ptr<const TapPlan> old_plan;
        };
        std::vector<TapChange> tap_changes;
        std::vector<std::shared_ptr<SubRecord>> old_subs;
        std::vector<std::vector<std::shared_ptr<TapSubRecord>>> old_tap_subs;
        std::shared_ptr<const EntryPlan> old_plan;
        struct Disabled {
            KilnGameFuncDisabledFn fn = nullptr;
            KilnHandle handle = 0;
            void* user = nullptr;
            std::shared_ptr<const void> record;
        };
        std::vector<Disabled> notify;
        std::string label, owner_label;
        uint32_t removed = 0;
        {
            std::lock_guard l(mu);
            bool entry_hit = false;
            size_t hits = 0;
            for (const auto& s : cf.subs) {
                const bool h = hit(s->handle, s->owner);
                entry_hit = entry_hit || h;
                if (h && s->on_disabled) ++hits;
                if (s->handle == handle) {
                    label = s->label;
                    owner_label = s->owner_name;
                }
            }
            for (uint32_t t = 0; t < cf.tap_count; ++t) {
                const ColdTap& ct = cold_taps[cf.tap_offset + t];
                for (const auto& s : ct.subs) {
                    if (hit(s->handle, s->owner) && s->on_disabled) ++hits;
                    if (s->handle == handle) {
                        label = s->label;
                        owner_label = s->owner_name;
                    }
                }
            }
            notify.reserve(hits);
            if (entry_hit) {
                keep.reserve(cf.subs.size());
                for (const auto& s : cf.subs)
                    if (!hit(s->handle, s->owner)) keep.push_back(s);
                new_plan = build_entry_plan(cf, keep);
            }
            for (uint32_t t = 0; t < cf.tap_count; ++t) {
                const uint32_t flat = cf.tap_offset + t;
                const ColdTap& ct = cold_taps[flat];
                bool tap_hit = false;
                for (const auto& s : ct.subs) tap_hit = tap_hit || hit(s->handle, s->owner);
                if (!tap_hit) continue;
                TapChange& c = tap_changes.emplace_back();
                c.flat_idx = flat;
                c.keep.reserve(ct.subs.size());
                for (const auto& s : ct.subs)
                    if (!hit(s->handle, s->owner)) c.keep.push_back(s);
                c.new_plan = build_tap_plan(c.keep);
            }
            old_tap_subs.reserve(tap_changes.size());

            // Commit (nothing below throws).
            auto drop = [&](auto& rec) {
                rec->active.store(false, std::memory_order_release);
                if (rec->handle == handle) rec->faulted.store(true, std::memory_order_release);
                handles.erase(rec->handle);
                if (rec->on_disabled) notify.push_back(Disabled{rec->on_disabled, rec->handle, rec->user, rec});
                ++removed;
            };
            if (entry_hit) {
                for (auto& s : cf.subs)
                    if (hit(s->handle, s->owner)) drop(s);
                if (cf.plan) cf.plan->any_disabled.store(1, std::memory_order_release);
                old_subs.swap(cf.subs);
                cf.subs.swap(keep);
                old_plan = std::move(cf.plan);
                cf.plan = std::move(new_plan);
                hf.plan_raw.store(cf.plan.get(), std::memory_order_seq_cst);
                hf.live_subs.store(cf.plan->total_n, std::memory_order_release);
            }
            for (TapChange& c : tap_changes) {
                HotTap& ht = hot_taps[c.flat_idx];
                ColdTap& ct = cold_taps[c.flat_idx];
                for (auto& s : ct.subs)
                    if (hit(s->handle, s->owner)) drop(s);
                if (ct.plan) ct.plan->any_disabled.store(1, std::memory_order_release);
                old_tap_subs.emplace_back().swap(ct.subs);
                ct.subs.swap(c.keep);
                c.old_plan = std::move(ct.plan);
                ct.plan = std::move(c.new_plan);
                ht.plan_raw.store(ct.plan.get(), std::memory_order_seq_cst);
                ht.live_subs.store(ct.plan->count, std::memory_order_release);
            }
        }
        if (removed == 0) return;
        old_subs.clear();
        old_tap_subs.clear();
        ebr::retire(std::move(old_plan));
        for (TapChange& c : tap_changes) ebr::retire(std::move(c.old_plan));
        if (env.notify_changed) env.notify_changed(env.ctx);
        if (env.report_fault) {
            GameFunctionFault f;
            f.func_id = cf.id;
            f.where = where;
            f.owner = owner;
            f.owner_name = owner_label;
            f.label = label;
            f.handle = handle;
            f.also_disabled = removed - 1;
            env.report_fault(env.ctx, f);
        }
        for (const Disabled& d : notify) {
            try {
                d.fn(d.handle, d.user);
            } catch (...) {
            }
        }
    }

    static std::string tap_where(const ColdTap& ct, uint32_t mode) {
        return "tap " + ct.name + (mode == KILN_GF_TAP_OBSERVE ? " (observe)" : " (modify)");
    }

    // Fast-path 31-in-32 sampled timing credit: skips SubscriberTimer only when no outer timing::Scope (including raw
    // kiln.hooks HandlerTimers) is currently running on this thread, matching Scope<Clock>'s exact nesting semantics.
    KILN_GF_ALWAYS_INLINE static bool try_credit_sampled_timing(void* account) noexcept {
        if (kiln::hooks::timing::scope_running()) [[unlikely]] return false;
        const size_t tid = kiln::hooks::timing::detail::thread_slot();
        if (tid >= kiln::hooks::timing::Counter::kDirectSlots) [[unlikely]] return false;
        auto* counter = static_cast<kiln::hooks::timing::Counter*>(account);
        auto& s = counter->slots[tid];
        if (!s.sampled || kiln::hooks::timing::exact_forced()) [[unlikely]] return false;
        const uint64_t c = s.calls.load(std::memory_order_relaxed);
        if ((c & kiln::hooks::timing::Counter::kSampleMask) == 0) [[unlikely]] return false;
        s.calls.store(c + 1, std::memory_order_relaxed);
        s.ticks.store(s.ticks.load(std::memory_order_relaxed) + s.est_ticks, std::memory_order_relaxed);
        return true;
    }

    KILN_GF_NOINLINE bool invoke_sub_timed_cold(void* account, KilnGameFuncFn fn, KilnGameFuncCall* call, void* user,
                                                volatile const bool* in_original) const {
        return env.timed_invoke_sub(env.ctx, account, fn, call, user, in_original);
    }

    KILN_GF_NOINLINE bool invoke_tap_timed_cold(void* account, KilnGameTapFn fn, KilnRegisters* regs, uintptr_t caller,
                                                void* user) const {
        return env.timed_invoke_tap(env.ctx, account, fn, regs, caller, user);
    }

    KILN_GF_ALWAYS_INLINE bool invoke_sub(KilnGameFuncFn fn, KilnGameFuncCall* call, void* user,
                                          volatile const bool* in_original = nullptr, void* account = nullptr) const {
        if (account && env.timed_invoke_sub) {
            if (!env.account_is_timing_counter || !env.guarded_invoke_sub || !try_credit_sampled_timing(account))
                [[unlikely]] {
                return invoke_sub_timed_cold(account, fn, call, user, in_original);
            }
        }
        if (env.guarded_invoke_sub) return env.guarded_invoke_sub(env.ctx, fn, call, user, in_original);
        fn(call, user);
        return true;
    }

    KILN_GF_ALWAYS_INLINE bool invoke_tap(KilnGameTapFn fn, KilnRegisters* regs, uintptr_t caller, void* user,
                                          void* account = nullptr) const {
        if (account && env.timed_invoke_tap) {
            if (!env.account_is_timing_counter || !env.guarded_invoke_tap || !try_credit_sampled_timing(account))
                [[unlikely]] {
                return invoke_tap_timed_cold(account, fn, regs, caller, user);
            }
        }
        if (env.guarded_invoke_tap) return env.guarded_invoke_tap(env.ctx, fn, regs, caller, user);
        fn(regs, caller, user);
        return true;
    }

    // Cold fault helpers keep rollback + disable_faulted out of the hot dispatch I-cache.
    KILN_GF_NOINLINE void handle_before_int_fault(uint32_t func_idx, const EntryPlan* plan, const SubMeta& meta,
                                                  KilnCallFrame* frame, KilnGameFuncCall& call, uint32_t prev_flags,
                                                  uint64_t g0, uint64_t g1, uint64_t g2, uint64_t g3,
                                                  uint64_t saved_rax) {
        call.flags = prev_flags;
        frame->gpr[0] = g0;
        frame->gpr[1] = g1;
        frame->gpr[2] = g2;
        frame->gpr[3] = g3;
        frame->rax = saved_rax;
        report_before_fault(func_idx, plan, meta);
    }

    KILN_GF_NOINLINE void handle_before_fault(uint32_t func_idx, const EntryPlan* plan, const SubMeta& meta,
                                              KilnCallFrame* frame, KilnGameFuncCall& call, uint32_t prev_flags,
                                              const SavedArgs& saved_args, uint64_t saved_rax,
                                              const SavedXmm& saved_xmm0r) {
        call.flags = prev_flags;
        std::memcpy(frame, &saved_args, sizeof(saved_args));
        frame->rax = saved_rax;
        std::memcpy(frame->xmm0r, &saved_xmm0r, sizeof(saved_xmm0r));
        report_before_fault(func_idx, plan, meta);
    }

    KILN_GF_NOINLINE void report_before_fault(uint32_t func_idx, const EntryPlan* plan, const SubMeta& meta) {
        meta.rec->faulted.store(true, std::memory_order_release);
        meta.rec->active.store(false, std::memory_order_release);
        plan->any_disabled.store(1, std::memory_order_release);
        cold_funcs[func_idx].fault_count.fetch_add(1, std::memory_order_relaxed);
        disable_faulted(func_idx, meta.owner, meta.rec->handle, "before");
    }

    KILN_GF_NOINLINE void handle_after_int_fault(uint32_t func_idx, const EntryPlan* plan, const SubMeta& meta,
                                                 KilnCallFrame* frame, uint64_t saved_rax, bool unwinding) noexcept {
        frame->rax = saved_rax;
        report_after_fault(func_idx, plan, meta, unwinding);
    }

    KILN_GF_NOINLINE void handle_after_fault(uint32_t func_idx, const EntryPlan* plan, const SubMeta& meta,
                                             KilnCallFrame* frame, uint64_t saved_rax, const SavedXmm& saved_xmm0r,
                                             bool unwinding) noexcept {
        frame->rax = saved_rax;
        std::memcpy(frame->xmm0r, &saved_xmm0r, sizeof(saved_xmm0r));
        report_after_fault(func_idx, plan, meta, unwinding);
    }

    KILN_GF_NOINLINE void report_after_fault(uint32_t func_idx, const EntryPlan* plan, const SubMeta& meta,
                                            bool unwinding) noexcept {
        meta.rec->faulted.store(true, std::memory_order_release);
        meta.rec->active.store(false, std::memory_order_release);
        plan->any_disabled.store(1, std::memory_order_release);
        cold_funcs[func_idx].fault_count.fetch_add(1, std::memory_order_relaxed);
        try {
            disable_faulted(func_idx, meta.owner, meta.rec->handle, unwinding ? "after, while unwinding" : "after");
        } catch (...) {
        }
    }

    KILN_GF_NOINLINE void handle_observe_fault(uint32_t func_idx, const EntryPlan* plan, const SubMeta& meta) {
        meta.rec->faulted.store(true, std::memory_order_release);
        meta.rec->active.store(false, std::memory_order_release);
        plan->any_disabled.store(1, std::memory_order_release);
        cold_funcs[func_idx].fault_count.fetch_add(1, std::memory_order_relaxed);
        disable_faulted(func_idx, meta.owner, meta.rec->handle, "observe");
    }

    KILN_GF_NOINLINE void handle_tap_fault(uint32_t func_idx, uint32_t flat_tap_idx, const TapPlan* plan,
                                           const TapSubMeta& meta, uint32_t mode) {
        meta.rec->faulted.store(true, std::memory_order_release);
        meta.rec->active.store(false, std::memory_order_release);
        plan->any_disabled.store(1, std::memory_order_release);
        cold_taps[flat_tap_idx].fault_count.fetch_add(1, std::memory_order_relaxed);
        disable_faulted(func_idx, meta.owner, meta.handle, tap_where(cold_taps[flat_tap_idx], mode));
    }

    KilnResult run_original(uint32_t func_idx, const FakeRecord* fake, KilnCallFrame* frame, OrigMode orig_mode,
                            uintptr_t direct_target, uint32_t nstack) {
        if (fake && fake->fn) return fake->fn(frame, fake->user);
        if (orig_mode == OrigMode::LiveHook) {
            if (env.call_original_frame) return env.call_original_frame(env.ctx, frame);
            return KILN_OK;
        }
        if (orig_mode == OrigMode::DirectTarget) {
            uintptr_t call_addr = direct_target;
            KilnHandle cont_link = 0;
            const KilnHandle entry_hook = hot_funcs[func_idx].hook_handle.load(std::memory_order_acquire);
            if (entry_hook != 0 && env.entry_continuation) {
                const uintptr_t cont = env.entry_continuation(env.ctx, entry_hook);
                if (cont != 0) {
                    call_addr = cont;
                    cont_link = entry_hook;
                }
            }
            if (call_addr == 0 || !env.call_with_frame) return KILN_ERR_UNAVAILABLE;
            CallerScope caller_scope(env, cont_link);
            if (!env.call_with_frame(env.ctx, call_addr, frame, nstack)) {
                cold_funcs[func_idx].fault_count.fetch_add(1, std::memory_order_relaxed);
                return KILN_GF_ERR_FAULTED;
            }
            return KILN_OK;
        }
        return KILN_OK;
    }

    bool has_overlapping_hook_locked(uintptr_t target, uint32_t skip_func, uint32_t skip_tap,
                                     bool skip_is_tap) const noexcept {
        if (target == 0) return false;
        auto overlaps = [target](uintptr_t other, size_t other_len) noexcept -> bool {
            if (other == 0 || other == target) return false;
            if (target < other) return other - target < kMinPatchBytes;
            return target - other < std::max<uintptr_t>(other_len, kMinPatchBytes);
        };
        for (uint32_t fi = 0; fi < num_funcs; ++fi) {
            const ColdFunc& cf = cold_funcs[fi];
            if (!(!skip_is_tap && fi == skip_func)) {
                if ((cf.hooked || cf.wrapped || !cf.subs.empty()) && overlaps(cf.address, cf.patch_len)) return true;
            }
            for (uint32_t ti = 0; ti < cf.tap_count; ++ti) {
                if (skip_is_tap && fi == skip_func && ti == skip_tap) continue;
                const ColdTap& other = cold_taps[cf.tap_offset + ti];
                if ((other.hooked || !other.subs.empty()) && overlaps(other.address, other.patch_len)) return true;
            }
        }
        return false;
    }

    size_t installed_patch_len(uintptr_t target) const {
        return env.patch_len ? env.patch_len(env.ctx, target) : 0;
    }

    struct CallerScope {
        const Env& env;
        KilnHandle link = 0;
        uintptr_t prev = 0;
        CallerScope(const Env& e, KilnHandle l) noexcept : env(e), link(e.exchange_caller ? l : 0) {
            if (link) prev = env.exchange_caller(env.ctx, link, 0);
        }
        ~CallerScope() {
            if (link) env.exchange_caller(env.ctx, link, prev);
        }
        CallerScope(const CallerScope&) = delete;
        CallerScope& operator=(const CallerScope&) = delete;
    };

    inline bool sub_is_active(const HotFunc& hf, const EntryPlan* plan, const SubMeta& m) const noexcept {
        if (plan->any_disabled.load(std::memory_order_acquire) == 0 &&
            hf.plan_raw.load(std::memory_order_acquire) == plan) [[likely]] {
            return true;
        }
        return m.rec->active.load(std::memory_order_acquire);
    }

    inline bool tap_sub_is_active(const HotTap& ht, const TapPlan* plan, const TapSubMeta& m) const noexcept {
        if (plan->any_disabled.load(std::memory_order_acquire) == 0 &&
            ht.plan_raw.load(std::memory_order_acquire) == plan) [[likely]] {
            return true;
        }
        return m.rec->active.load(std::memory_order_acquire);
    }

    // Cold fallback when EBR slot allocation failed (thread teardown / OOM): pins shared_ptrs under mu.
    KILN_GF_NOINLINE uintptr_t dispatch_entry_live_no_ebr(uint32_t func_idx, HotFunc& hf, ebr::ReadGuard& guard,
                                                          KilnCallFrame* frame) {
        std::shared_ptr<const EntryPlan> pinned_plan;
        std::shared_ptr<FakeRecord> pinned_fake;
        {
            std::lock_guard l(mu);
            pinned_plan = cold_funcs[func_idx].plan;
            pinned_fake = cold_funcs[func_idx].fake;
        }
        const uintptr_t caller = pinned_plan->needs_caller ? resolve_live_caller_slow(hf, frame) : 0;
        (void)dispatch_entry_with_plan(func_idx, hf, pinned_plan.get(), pinned_fake.get(), guard, frame, caller,
                                       OrigMode::LiveHook, 0, false, 0);
        return KILN_TYPED_SKIP;
    }

    KILN_GF_NOINLINE uintptr_t dispatch_before_only_guarded_fp(uint32_t func_idx, HotFunc& hf, const EntryPlan* plan,
                                                               KilnCallFrame* frame, uintptr_t caller) {
        KilnGameFuncCall call{};
        call.size = sizeof(call);
        call.flags = 0;
        call.func_id = hf.stable_id;
        call.frame = frame;
        call.caller = caller;

        const bool cancel_allowed = (hf.modes & KILN_GF_MODE_CANCEL) != 0;
        const uint32_t bn = plan->before_n;
        const HotSub* bsubs = plan->before_subs();
        const SubMeta* bmeta = plan->before_meta();

        for (uint32_t bi = 0; bi < bn; ++bi) {
            if (!sub_is_active(hf, plan, bmeta[bi])) [[unlikely]] continue;
            const HotSub& sub = bsubs[bi];
            call.handle = sub.handle;
            call.reserved = nullptr;
            const uint32_t prev_flags = call.flags;
            SavedArgs saved_args;
            std::memcpy(&saved_args, frame, sizeof(saved_args));
            const uint64_t saved_rax = frame->rax;
            SavedXmm saved_xmm0r;
            std::memcpy(&saved_xmm0r, frame->xmm0r, sizeof(saved_xmm0r));
            if (!invoke_sub(sub.fn, &call, sub.user, nullptr, sub.account)) [[unlikely]] {
                handle_before_fault(func_idx, plan, bmeta[bi], frame, call, prev_flags, saved_args, saved_rax,
                                    saved_xmm0r);
                continue;
            }
            if (cancel_allowed) {
                if ((call.flags & KILN_GF_CALL_CANCELLED) != 0) [[unlikely]] {
                    return KILN_TYPED_SKIP;
                }
            } else {
                call.flags &= ~KILN_GF_CALL_CANCELLED;
            }
        }
        return KILN_TYPED_CONTINUE;
    }

    // Dedicated compact live-trampoline fast path for PlanKind::AfterOnly (e.g. build/ItemFind, ~6M calls/min):
    // bypasses the full dispatch_handlers stack frame, skips fake/OrigMode/filter_priority/cancel/override machinery,
    // skips 16B xmm0r save/restore when !plan->has_fp_ret, and preserves exact AfterGuard unwind + fault rollback.
    KILN_GF_NOINLINE void dispatch_after_only_live(uint32_t func_idx, HotFunc& hf, const EntryPlan* plan,
                                                   ebr::ReadGuard& guard, KilnCallFrame* frame, uintptr_t caller) {
        KilnGameFuncCall call{};
        call.size = sizeof(call);
        call.flags = 0;
        call.func_id = hf.stable_id;
        call.frame = frame;
        call.caller = caller;

        const uint32_t an = plan->after_n;
        const HotSub* asubs = plan->after_subs();
        const SubMeta* ameta = plan->after_meta();
        const bool fp_ret = plan->has_fp_ret;

        auto run_after = [&](bool unwinding) noexcept {
            if (unwinding) call.flags |= KILN_GF_CALL_UNWINDING;
            for (uint32_t ai = 0; ai < an; ++ai) {
                if (!sub_is_active(hf, plan, ameta[ai])) [[unlikely]] continue;
                const HotSub& sub = asubs[ai];
                call.handle = sub.handle;
                call.reserved = nullptr;
                const uint64_t saved_rax = frame->rax;
                SavedXmm saved_xmm0r{};
                if (fp_ret) [[unlikely]] {
                    std::memcpy(&saved_xmm0r, frame->xmm0r, sizeof(saved_xmm0r));
                }
                bool ok = false;
                try {
                    ok = invoke_sub(sub.fn, &call, sub.user, nullptr, sub.account);
                } catch (...) {
                    ok = false;
                }
                if (!ok) [[unlikely]] {
                    if (fp_ret) {
                        handle_after_fault(func_idx, plan, ameta[ai], frame, saved_rax, saved_xmm0r, unwinding);
                    } else {
                        handle_after_int_fault(func_idx, plan, ameta[ai], frame, saved_rax, unwinding);
                    }
                }
            }
        };

        struct LiveAfterGuard {
            decltype(run_after)& fn;
            ebr::ReadGuard& rg;
            bool ran = false;
            LiveAfterGuard(decltype(run_after)& f, ebr::ReadGuard& g) noexcept : fn(f), rg(g) {}
            ~LiveAfterGuard() noexcept {
                if (!ran) [[unlikely]] {
                    rg.mark_unwinding();
                    fn(true);
                }
            }
            LiveAfterGuard(const LiveAfterGuard&) = delete;
            LiveAfterGuard& operator=(const LiveAfterGuard&) = delete;
        };

        LiveAfterGuard after_guard(run_after, guard);
        if (env.call_original_frame) [[likely]] {
            (void)env.call_original_frame(env.ctx, frame);
        }
        after_guard.ran = true;
        run_after(false);
    }

    // Specialized live trampoline dispatcher: zero shared_ptr locals, lazy caller lookup (plan->needs_caller),
    // inline scalar-rollback BeforeOnly fast path for integer-only functions (even when timed/guarded in production),
    // compact AfterOnly fast path, and direct KILN_TYPED_CONTINUE return on uncancelled BeforeOnly / Empty.
    uintptr_t dispatch_entry_live(uint32_t func_idx, HotFunc& hf, KilnCallFrame* frame) {
        ebr::ReadGuard guard;
        if (!guard.active()) [[unlikely]] {
            return dispatch_entry_live_no_ebr(func_idx, hf, guard, frame);
        }
        const EntryPlan* plan = hf.plan_raw.load(ebr::kGuardedLoad);
        const FakeRecord* fake = hf.fake_raw.load(ebr::kGuardedLoad);

        if (fake == nullptr) [[likely]] {
            if (plan->kind == PlanKind::Empty) return KILN_TYPED_CONTINUE;
            const uintptr_t caller = plan->needs_caller ? resolve_live_caller_slow(hf, frame) : 0;
            if (plan->kind == PlanKind::BeforeOnly) {
                const bool guarded = (env.timed_invoke_sub != nullptr || env.guarded_invoke_sub != nullptr);
                if (guarded && (plan->has_fp_args || plan->has_fp_ret)) {
                    return dispatch_before_only_guarded_fp(func_idx, hf, plan, frame, caller);
                }
                KilnGameFuncCall call{};
                call.size = sizeof(call);
                call.flags = 0;
                call.func_id = hf.stable_id;
                call.frame = frame;
                call.caller = caller;

                const bool cancel_allowed = (hf.modes & KILN_GF_MODE_CANCEL) != 0;
                const uint32_t bn = plan->before_n;
                const HotSub* bsubs = plan->before_subs();
                const SubMeta* bmeta = plan->before_meta();

                if (!guarded) {
                    for (uint32_t bi = 0; bi < bn; ++bi) {
                        if (!sub_is_active(hf, plan, bmeta[bi])) [[unlikely]] continue;
                        const HotSub& sub = bsubs[bi];
                        call.handle = sub.handle;
                        call.reserved = nullptr;
                        sub.fn(&call, sub.user);
                        if (cancel_allowed) {
                            if ((call.flags & KILN_GF_CALL_CANCELLED) != 0) [[unlikely]] {
                                return KILN_TYPED_SKIP;
                            }
                        } else {
                            call.flags &= ~KILN_GF_CALL_CANCELLED;
                        }
                    }
                    return KILN_TYPED_CONTINUE;
                }

                // Production integer-only guarded/timed BeforeOnly fast path: saves only gpr[0..3] + rax in scalar
                // locals (zero 96B SavedArgs copy, zero /GS canary, 31-in-32 sampled inline timing, full SEH).
                for (uint32_t bi = 0; bi < bn; ++bi) {
                    if (!sub_is_active(hf, plan, bmeta[bi])) [[unlikely]] continue;
                    const HotSub& sub = bsubs[bi];
                    call.handle = sub.handle;
                    call.reserved = nullptr;
                    const uint32_t prev_flags = call.flags;
                    const uint64_t g0 = frame->gpr[0];
                    const uint64_t g1 = frame->gpr[1];
                    const uint64_t g2 = frame->gpr[2];
                    const uint64_t g3 = frame->gpr[3];
                    const uint64_t saved_rax = frame->rax;
                    if (!invoke_sub(sub.fn, &call, sub.user, nullptr, sub.account)) [[unlikely]] {
                        handle_before_int_fault(func_idx, plan, bmeta[bi], frame, call, prev_flags, g0, g1, g2, g3,
                                                saved_rax);
                        continue;
                    }
                    if (cancel_allowed) {
                        if ((call.flags & KILN_GF_CALL_CANCELLED) != 0) [[unlikely]] {
                            return KILN_TYPED_SKIP;
                        }
                    } else {
                        call.flags &= ~KILN_GF_CALL_CANCELLED;
                    }
                }
                return KILN_TYPED_CONTINUE;
            }
            if (plan->kind == PlanKind::AfterOnly) {
                dispatch_after_only_live(func_idx, hf, plan, guard, frame, caller);
                return KILN_TYPED_SKIP;
            }
            (void)dispatch_entry_with_plan(func_idx, hf, plan, nullptr, guard, frame, caller, OrigMode::LiveHook, 0,
                                           false, 0);
            return KILN_TYPED_SKIP;
        }

        const uintptr_t caller = plan->needs_caller ? resolve_live_caller_slow(hf, frame) : 0;
        (void)dispatch_entry_with_plan(func_idx, hf, plan, fake, guard, frame, caller, OrigMode::LiveHook, 0, false, 0);
        return KILN_TYPED_SKIP;
    }

    KilnResult dispatch_entry_impl(uint32_t func_idx, KilnCallFrame* frame, uintptr_t caller, OrigMode orig_mode,
                                   uintptr_t direct_target = 0, bool filter_priority = false,
                                   int32_t below_priority = 0, const FakeRecord* pinned_fake_ptr = nullptr) {
        if (func_idx >= num_funcs || !frame) return KILN_ERR_INVALID_ARGUMENT;
        HotFunc& hf = hot_funcs[func_idx];
        ebr::ReadGuard guard;
        std::shared_ptr<const EntryPlan> pinned_plan;
        std::shared_ptr<FakeRecord> pinned_fake_sp;
        const EntryPlan* plan = nullptr;
        const FakeRecord* fake = pinned_fake_ptr;
        if (guard.active()) [[likely]] {
            plan = hf.plan_raw.load(ebr::kGuardedLoad);
            if (!fake) fake = hf.fake_raw.load(ebr::kGuardedLoad);
        } else {
            std::lock_guard l(mu);
            pinned_plan = cold_funcs[func_idx].plan;
            plan = pinned_plan.get();
            if (!fake) {
                pinned_fake_sp = cold_funcs[func_idx].fake;
                fake = pinned_fake_sp.get();
            }
        }
        return dispatch_entry_with_plan(func_idx, hf, plan, fake, guard, frame, caller, orig_mode, direct_target,
                                        filter_priority, below_priority);
    }

    template<typename Scalar = void>
    void run_observe_phase(uint32_t func_idx, const HotFunc& hf, const EntryPlan* plan, const KilnCallFrame* frame,
                           const KilnGameFuncCall& call, bool filter_priority, int32_t below_priority, bool completed_live) {
        const uint32_t on = plan->observe_n;
        if (on == 0) return;
        const HotSub* osubs = plan->observe_subs();
        const SubMeta* ometa = plan->observe_meta();

        // Fast path for 87.3% of cataloged functions with stack_args == 0: zero stack-array allocation/copy!
        if (hf.stack_args == 0 || !frame->stack) {
            for (uint32_t oi = 0; oi < on; ++oi) {
                if constexpr (std::is_void_v<Scalar>) {
                    if (!completed_live && ometa[oi].catalog) continue;
                }
                if ((filter_priority && ometa[oi].priority >= below_priority) || !sub_is_active(hf, plan, ometa[oi]))
                    continue;
                const HotSub& sub = osubs[oi];
                if constexpr (!std::is_void_v<Scalar>) {
                    // One copied integer is the entire observation contract. Use
                    // the same checked adapter without materializing a mutable
                    // v1 frame. Keep timing-enabled and general records on v1.
                    if (!sub.account && sub.fn == Scalar::observe) {
                        if (!Scalar::notify(static_cast<uint32_t>(frame->gpr[0]), sub.user)) [[unlikely]]
                            handle_observe_fault(func_idx, plan, ometa[oi]);
                        continue;
                    }
                }
                KilnCallFrame snap = *frame;
                snap.stack = nullptr;
                KilnGameFuncCall obs_call = call;
                obs_call.frame = &snap;
                obs_call.handle = sub.handle;
                obs_call.reserved = nullptr;
                if (!invoke_sub(sub.fn, &obs_call, sub.user, nullptr, sub.account)) [[unlikely]] {
                    handle_observe_fault(func_idx, plan, ometa[oi]);
                }
            }
            return;
        }

        // Only the stack-copy path needs a preliminary scan. The register-only
        // path already tests each subscription before touching its snapshot.
        bool any_observe = false;
        for (uint32_t oi = 0; oi < on; ++oi) {
            if ((!filter_priority || ometa[oi].priority < below_priority) && sub_is_active(hf, plan, ometa[oi])) {
                any_observe = true;
                break;
            }
        }
        if (!any_observe) return;
        uint64_t saved_stack[KILN_SIG_MAX_ARGS];  // uninitialized; only [0..nstack) copied
        const uint32_t nstack = std::min<uint32_t>(hf.stack_args, KILN_SIG_MAX_ARGS - 4);
        std::memcpy(saved_stack, frame->stack, static_cast<size_t>(nstack) * sizeof(uint64_t));

        for (uint32_t oi = 0; oi < on; ++oi) {
            if (!completed_live && ometa[oi].catalog) continue;
            if ((filter_priority && ometa[oi].priority >= below_priority) || !sub_is_active(hf, plan, ometa[oi]))
                continue;
            const HotSub& sub = osubs[oi];
            KilnCallFrame snap = *frame;
            uint64_t obs_stack[KILN_SIG_MAX_ARGS];  // uninitialized; only [0..nstack) copied
            std::memcpy(obs_stack, saved_stack, static_cast<size_t>(nstack) * sizeof(uint64_t));
            snap.stack = obs_stack;
            KilnGameFuncCall obs_call = call;
            obs_call.frame = &snap;
            obs_call.handle = sub.handle;
            obs_call.reserved = nullptr;
            if (!invoke_sub(sub.fn, &obs_call, sub.user, nullptr, sub.account)) [[unlikely]] {
                handle_observe_fault(func_idx, plan, ometa[oi]);
            }
        }
    }

    // All empty plans still go through the dispatcher's unwind barrier. A typed
    // fixture action needs no register frame when there is nobody to observe it.
    template<typename Original>
    static KILN_GF_ALWAYS_INLINE auto dispatch_empty(ebr::ReadGuard& guard, Original original) {
        guard.mark_unwinding();
        const auto result = original();
        guard.clear_unwinding();
        return result;
    }

    template<typename Scalar = void>
    KILN_GF_ALWAYS_INLINE KilnResult dispatch_entry_with_plan(
                                        uint32_t func_idx, HotFunc& hf, const EntryPlan* plan, const FakeRecord* fake,
                                        ebr::ReadGuard& guard, KilnCallFrame* frame, uintptr_t caller,
                                        OrigMode orig_mode, uintptr_t direct_target, bool filter_priority,
                                        int32_t below_priority, CommunityTrace* trace = nullptr) {
        // Specialized ObserveOnly fast path: no BEFORE, no AfterGuard, no AFTER, no OVERRIDE.
        if (plan->kind == PlanKind::ObserveOnly) {
            // No AfterGuard marks an unwind out of the original here: mark it around the call (cleared on return).
            guard.mark_unwinding();
            const KilnResult orig_rc = run_original(func_idx, fake, frame, orig_mode, direct_target, hf.stack_args);
            guard.clear_unwinding();
            KilnGameFuncCall call{};
            call.size = sizeof(call);
            call.flags = 0;
            call.func_id = hf.stable_id;
            call.frame = frame;
            call.caller = caller;
            run_observe_phase<Scalar>(func_idx, hf, plan, frame, call, filter_priority, below_priority,
                orig_mode == OrigMode::LiveHook && !fake && orig_rc == KILN_OK);
            return orig_rc;
        }

        // Specialized Empty fast path (e.g. active fake with 0 subs or invoke_hook_for_test with 0 subs).
        if (plan->kind == PlanKind::Empty) {
            return dispatch_empty(guard, [&] {
                return run_original(func_idx, fake, frame, orig_mode, direct_target, hf.stack_args);
            });
        }

        return dispatch_handlers<Scalar>(func_idx, hf, plan, fake, guard, frame, caller, orig_mode,
                                          direct_target, filter_priority, below_priority, trace);
    }

    template<typename Scalar>
    KILN_GF_ALWAYS_INLINE void deliver_after(uint32_t func_idx, const EntryPlan* plan, const HotSub& sub,
                                             const SubMeta& meta, KilnCallFrame* frame, KilnGameFuncCall& call,
                                             bool unwinding) noexcept {
        call.handle = sub.handle;
        call.reserved = nullptr;
        if constexpr (!std::is_void_v<Scalar>) {
            // The outcome is read-only, including for owed cleanup.
            if (!Scalar::template checked_handler<KILN_GF_PHASE_AFTER>(sub, call)) [[unlikely]]
                report_after_fault(func_idx, plan, meta, unwinding);
        } else {
            const uint64_t saved_rax = frame->rax;
            const bool fp_ret = plan->has_fp_ret;
            SavedXmm saved_xmm0r{};
            if (fp_ret) [[unlikely]] {
                std::memcpy(&saved_xmm0r, frame->xmm0r, sizeof(saved_xmm0r));
            }
            bool ok = false;
            try {
                ok = invoke_sub(sub.fn, &call, sub.user, nullptr, sub.account);
            } catch (...) {
                ok = false;
            }
            if (!ok) [[unlikely]] {
                if (fp_ret) {
                    handle_after_fault(func_idx, plan, meta, frame, saved_rax, saved_xmm0r, unwinding);
                } else {
                    handle_after_int_fault(func_idx, plan, meta, frame, saved_rax, unwinding);
                }
            }
        }
    }

    // Keep cancellation tracking, after guards and replacement state out of
    // empty and observation-only entry frames, including ordinary v1 dispatch.
    template<typename Scalar>
    KilnResult dispatch_handlers(uint32_t func_idx, HotFunc& hf, const EntryPlan* plan, const FakeRecord* fake,
                                 ebr::ReadGuard& guard, KilnCallFrame* frame, uintptr_t caller, OrigMode orig_mode,
                                 uintptr_t direct_target, bool filter_priority, int32_t below_priority, CommunityTrace* trace) {
        constexpr bool community = !std::is_void_v<Scalar>;
        if constexpr (community) {
            if (!trace) return KILN_ERR_INVALID_ARGUMENT;
        }
        KilnGameFuncCall call{};
        call.size = sizeof(call);
        call.flags = 0;
        call.func_id = hf.stable_id;
        call.frame = frame;
        call.caller = caller;

        // Specialized AfterOnly fast path: no BEFORE, no cancel tracking, no OVERRIDE, no OBSERVE.
        // A half-closed pair still needs the generic per-registration reach
        // check. It cannot be treated as a standalone after handler.
        if (plan->kind == PlanKind::AfterOnly && (!community || !trace->pair_before)) {
            const uint32_t an = plan->after_n;
            const HotSub* asubs = plan->after_subs();
            const SubMeta* ameta = plan->after_meta();
            bool after_ran = false;
            auto run_after = [&](bool unwinding) {
                if (after_ran) return;
                after_ran = true;
                if (unwinding) call.flags |= KILN_GF_CALL_UNWINDING;
                for (uint32_t ai = 0; ai < an; ++ai) {
                    if ((filter_priority && ameta[ai].priority >= below_priority) ||
                        !sub_is_active(hf, plan, ameta[ai]))
                        continue;
                    deliver_after<Scalar>(func_idx, plan, asubs[ai], ameta[ai], frame, call, unwinding);
                }
            };
            struct AfterGuard {
                decltype(run_after)& fn;
                ebr::ReadGuard& rg;
                bool& ran;
                AfterGuard(decltype(run_after)& f, ebr::ReadGuard& g, bool& r) noexcept : fn(f), rg(g), ran(r) {}
                ~AfterGuard() noexcept {
                    if (!ran) {
                        rg.mark_unwinding();
                        try {
                            fn(true);
                        } catch (...) {
                        }
                    }
                }
                AfterGuard(const AfterGuard&) = delete;
                AfterGuard& operator=(const AfterGuard&) = delete;
            };
            KilnResult orig_rc = KILN_OK;
            {
                AfterGuard after_guard(run_after, guard, after_ran);
                orig_rc = run_original(func_idx, fake, frame, orig_mode, direct_target, hf.stack_args);
                run_after(false);
            }
            return orig_rc;
        }

        // Specialized BeforeAfterOnly fast path (no OVERRIDE, no OBSERVE, <= 64 BEFORE subs):
        // zero std::vector allocation/EH frame, direct inline BEFORE + original + AFTER.
        if (!community && plan->kind == PlanKind::BeforeAfterOnly && plan->before_n <= 64) {
            const bool cancel_allowed = (hf.modes & KILN_GF_MODE_CANCEL) != 0;
            const uint32_t bn = plan->before_n;
            const HotSub* bsubs = plan->before_subs();
            const SubMeta* bmeta = plan->before_meta();
            const bool need_guard = env.timed_invoke_sub != nullptr || env.guarded_invoke_sub != nullptr;

            const SubMeta* canceller = nullptr;
            uint32_t cancel_idx = 0;
            uint64_t ran_before_mask = 0;

            for (uint32_t bi = 0; bi < bn; ++bi) {
                if ((filter_priority && bmeta[bi].priority >= below_priority) || !sub_is_active(hf, plan, bmeta[bi]))
                    continue;
                const HotSub& sub = bsubs[bi];
                call.handle = sub.handle;
                call.reserved = nullptr;
                if (!need_guard) {
                    sub.fn(&call, sub.user);
                } else if (!plan->has_fp_args && !plan->has_fp_ret) {
                    const uint32_t prev_flags = call.flags;
                    const uint64_t g0 = frame->gpr[0];
                    const uint64_t g1 = frame->gpr[1];
                    const uint64_t g2 = frame->gpr[2];
                    const uint64_t g3 = frame->gpr[3];
                    const uint64_t saved_rax = frame->rax;
                    if (!invoke_sub(sub.fn, &call, sub.user, nullptr, sub.account)) [[unlikely]] {
                        handle_before_int_fault(func_idx, plan, bmeta[bi], frame, call, prev_flags, g0, g1, g2, g3,
                                                saved_rax);
                        continue;
                    }
                } else {
                    const uint32_t prev_flags = call.flags;
                    SavedArgs saved_args;
                    std::memcpy(&saved_args, frame, sizeof(saved_args));
                    const uint64_t saved_rax = frame->rax;
                    SavedXmm saved_xmm0r;
                    std::memcpy(&saved_xmm0r, frame->xmm0r, sizeof(saved_xmm0r));
                    if (!invoke_sub(sub.fn, &call, sub.user, nullptr, sub.account)) [[unlikely]] {
                        handle_before_fault(func_idx, plan, bmeta[bi], frame, call, prev_flags, saved_args, saved_rax,
                                            saved_xmm0r);
                        continue;
                    }
                }
                if (cancel_allowed) {
                    ran_before_mask |= (uint64_t{1} << bi);
                    if ((call.flags & KILN_GF_CALL_CANCELLED) != 0) [[unlikely]] {
                        canceller = &bmeta[bi];
                        cancel_idx = bi;
                        break;
                    }
                } else {
                    call.flags &= ~KILN_GF_CALL_CANCELLED;
                }
            }

            auto reached = [&](const SubMeta& a) noexcept -> bool {
                if (a.owner != 0) {
                    bool has_active_below = false;
                    for (uint32_t bi = 0; bi < bn; ++bi) {
                        const SubMeta& bm = bmeta[bi];
                        if (bm.owner != a.owner || (filter_priority && bm.priority >= below_priority)) continue;
                        if ((ran_before_mask & (uint64_t{1} << bi)) != 0) return true;
                        if (bi > cancel_idx && bm.rec->active.load(std::memory_order_acquire)) has_active_below = true;
                    }
                    if (has_active_below) return false;
                }
                return chain_outer(a, *canceller);
            };

            const uint32_t an = plan->after_n;
            const HotSub* asubs = plan->after_subs();
            const SubMeta* ameta = plan->after_meta();
            bool after_ran = false;
            auto run_ba_after = [&](bool unwinding) {
                if (after_ran) return;
                after_ran = true;
                if (unwinding) call.flags |= KILN_GF_CALL_UNWINDING;
                for (uint32_t ai = 0; ai < an; ++ai) {
                    if ((filter_priority && ameta[ai].priority >= below_priority) ||
                        !sub_is_active(hf, plan, ameta[ai]))
                        continue;
                    if (canceller && !reached(ameta[ai])) [[unlikely]] continue;
                    deliver_after<Scalar>(func_idx, plan, asubs[ai], ameta[ai], frame, call, unwinding);
                }
            };
            struct BaAfterGuard {
                decltype(run_ba_after)& fn;
                ebr::ReadGuard& rg;
                bool& ran;
                BaAfterGuard(decltype(run_ba_after)& f, ebr::ReadGuard& g, bool& r) noexcept : fn(f), rg(g), ran(r) {}
                ~BaAfterGuard() noexcept {
                    if (!ran) [[unlikely]] {
                        rg.mark_unwinding();
                        try {
                            fn(true);
                        } catch (...) {
                        }
                    }
                }
                BaAfterGuard(const BaAfterGuard&) = delete;
                BaAfterGuard& operator=(const BaAfterGuard&) = delete;
            };

            KilnResult orig_rc = KILN_OK;
            {
                BaAfterGuard after_guard(run_ba_after, guard, after_ran);
                if (!canceller) [[likely]] {
                    orig_rc = run_original(func_idx, fake, frame, orig_mode, direct_target, hf.stack_args);
                }
                run_ba_after(false);
            }
            return orig_rc;
        }

        // General / BeforeOnly (offline or with fake) path.
        const bool cancel_allowed = (hf.modes & KILN_GF_MODE_CANCEL) != 0;
        const uint32_t bn = plan->before_n;
        const HotSub* bsubs = plan->before_subs();
        const SubMeta* bmeta = plan->before_meta();
        const bool need_guard = env.timed_invoke_sub != nullptr || env.guarded_invoke_sub != nullptr;

        const SubMeta* canceller = nullptr;
        uint32_t cancel_idx = 0;
        uint64_t ran_before_mask = 0;
        std::vector<uint8_t> ran_before_ext;  // only allocated if bn > 64 and cancel_allowed

        // 1. BEFORE: priority DESC, seq ASC
        for (uint32_t bi = 0; bi < bn; ++bi) {
            if constexpr (community) {
                trace->skipped = false;
                trace->before = bi;
            }
            if ((filter_priority && bmeta[bi].priority >= below_priority) || !sub_is_active(hf, plan, bmeta[bi]))
                continue;
            const HotSub& sub = bsubs[bi];
            call.handle = sub.handle;
            call.reserved = nullptr;
            if constexpr (community) {
                // The private scalar adapter exposes only an Edit copy and
                // commits it after successful validation. A rejected proposal
                // has no frame writes to roll back. Keep full v1 snapshots below.
                if (!Scalar::template checked_handler<KILN_GF_PHASE_BEFORE>(sub, call)) [[unlikely]] {
                    report_before_fault(func_idx, plan, bmeta[bi]);
                    continue;
                }
            } else if (!need_guard) {
                sub.fn(&call, sub.user);
            } else if (!plan->has_fp_args && !plan->has_fp_ret) {
                const uint32_t prev_flags = call.flags;
                const uint64_t g0 = frame->gpr[0];
                const uint64_t g1 = frame->gpr[1];
                const uint64_t g2 = frame->gpr[2];
                const uint64_t g3 = frame->gpr[3];
                const uint64_t saved_rax = frame->rax;
                if (!invoke_sub(sub.fn, &call, sub.user, nullptr, sub.account)) [[unlikely]] {
                    handle_before_int_fault(func_idx, plan, bmeta[bi], frame, call, prev_flags, g0, g1, g2, g3,
                                            saved_rax);
                    continue;
                }
            } else {
                const uint32_t prev_flags = call.flags;
                SavedArgs saved_args;
                std::memcpy(&saved_args, frame, sizeof(saved_args));
                const uint64_t saved_rax = frame->rax;
                SavedXmm saved_xmm0r;
                std::memcpy(&saved_xmm0r, frame->xmm0r, sizeof(saved_xmm0r));
                if (!invoke_sub(sub.fn, &call, sub.user, nullptr, sub.account)) [[unlikely]] {
                    handle_before_fault(func_idx, plan, bmeta[bi], frame, call, prev_flags, saved_args, saved_rax,
                                        saved_xmm0r);
                    continue;
                }
            }
            if constexpr (community) if (trace->skipped) continue;
            if (cancel_allowed) {
                if constexpr (community) {
                    trace->reached[bi / 64] |= uint64_t{1} << (bi % 64);
                } else if (bi < 64) {
                    ran_before_mask |= (uint64_t{1} << bi);
                } else {
                    if (ran_before_ext.empty()) ran_before_ext.assign(bn - 64, 0);
                    ran_before_ext[bi - 64] = 1;
                }
                if ((call.flags & KILN_GF_CALL_CANCELLED) != 0) [[unlikely]] {
                    canceller = &bmeta[bi];
                    cancel_idx = bi;
                    break;
                }
            } else {
                call.flags &= ~KILN_GF_CALL_CANCELLED;
            }
        }

        // Fixed reached_by_cancel: uses actual execution bitset (ran_before_mask) so skipped inactive BEFOREs never
        // falsely mark an owner's AFTER as reached.
        auto did_before_run = [&](uint32_t bi) noexcept -> bool {
            if constexpr (community) return (trace->reached[bi / 64] & (uint64_t{1} << (bi % 64))) != 0;
            if (bi < 64) return (ran_before_mask & (uint64_t{1} << bi)) != 0;
            const size_t ext_i = bi - 64;
            return ext_i < ran_before_ext.size() && ran_before_ext[ext_i] != 0;
        };
        auto reached_by_cancel = [&](const SubMeta& a) noexcept -> bool {
            if (a.owner != 0) {
                bool has_active_below = false;
                for (uint32_t bi = 0; bi < bn; ++bi) {
                    const SubMeta& bm = bmeta[bi];
                    if (bm.owner != a.owner || (filter_priority && bm.priority >= below_priority)) continue;
                    if (did_before_run(bi)) return true;
                    if (bi > cancel_idx && bm.rec->active.load(std::memory_order_acquire)) has_active_below = true;
                }
                if (has_active_below) return false;
            }
            return chain_outer(a, *canceller);
        };

        const uint32_t an = plan->after_n;
        const HotSub* asubs = plan->after_subs();
        const SubMeta* ameta = plan->after_meta();
        bool after_ran = false;
        auto run_after = [&](bool unwinding) {
            if (after_ran) return;
            after_ran = true;
            if (an == 0) return;
            if (unwinding) call.flags |= KILN_GF_CALL_UNWINDING;
            for (uint32_t ai = 0; ai < an; ++ai) {
                bool owed = false;
                if constexpr (community) {
                    // A scoped pair is reached by its own BEFORE registration. Once
                    // entered it owns its cleanup, even after close, fault or unwind.
                    if (trace->pair_before && trace->pair_before[ai] != kNoIndex) {
                        const uint32_t bi = trace->pair_before[ai];
                        if (bi >= bn || !(trace->entered[bi / 64] & (uint64_t{1} << (bi % 64)))) continue;
                        owed = true;
                    }
                }
                if (!owed) {
                    if ((filter_priority && ameta[ai].priority >= below_priority) || !sub_is_active(hf, plan, ameta[ai]))
                        continue;
                    if (canceller && !reached_by_cancel(ameta[ai])) continue;
                }
                deliver_after<Scalar>(func_idx, plan, asubs[ai], ameta[ai], frame, call, unwinding);
            }
        };

        struct AfterGuard {
            decltype(run_after)& fn;
            ebr::ReadGuard& rg;
            bool& ran;
            AfterGuard(decltype(run_after)& f, ebr::ReadGuard& g, bool& r) noexcept : fn(f), rg(g), ran(r) {}
            ~AfterGuard() noexcept {
                if (!ran) {
                    rg.mark_unwinding();
                    try {
                        fn(true);
                    } catch (...) {
                    }
                }
            }
            AfterGuard(const AfterGuard&) = delete;
            AfterGuard& operator=(const AfterGuard&) = delete;
        };

        // 2. ORIGINAL / OVERRIDE (when not cancelled), followed by 3. AFTER.
        KilnResult orig_rc = KILN_OK;
        {
            AfterGuard after_guard(run_after, guard, after_ran);
            if ((call.flags & KILN_GF_CALL_CANCELLED) == 0) {
                if (plan->override_n == 0) {
                    orig_rc = run_original(func_idx, fake, frame, orig_mode, direct_target, hf.stack_args);
                } else {
                    const HotSub* osubs = plan->override_subs();
                    const SubMeta* ometa = plan->override_meta();
                    uint32_t winner_i = kNoIndex;
                    for (uint32_t i = plan->override_n; i-- > 0;) {
                        if ((!filter_priority || ometa[i].priority < below_priority) &&
                            sub_is_active(hf, plan, ometa[i])) {
                            if constexpr (community) {
                                if (!Scalar::admit_override(osubs[i].user)) continue;
                            }
                            winner_i = i;
                            break;
                        }
                    }
                    if (winner_i != kNoIndex) {
                        const HotSub& win = osubs[winner_i];
                        const SubMeta& win_m = ometa[winner_i];
                        call.flags |= KILN_GF_CALL_OVERRIDDEN;
                        call.handle = win.handle;
                        OrigContext orig_ctx{};
                        orig_ctx.core = owner_core;
                        orig_ctx.expected_call = &call;
                        orig_ctx.frame = frame;
                        orig_ctx.fake = fake;
                        orig_ctx.orig_mode = orig_mode;
                        orig_ctx.func_idx = func_idx;
                        orig_ctx.direct_target = direct_target;
                        orig_ctx.nstack = hf.stack_args;
                        bool ok = false;
                        {
                            OrigScope scope(orig_ctx);
                            call.reserved = &orig_ctx;
                            if constexpr (community)
                                ok = Scalar::template checked_handler<KILN_GF_PHASE_OVERRIDE>(win, call);
                            else
                                ok = invoke_sub(win.fn, &call, win.user, &orig_ctx.in_original, win.account);
                            call.reserved = nullptr;
                        }
                        if (!ok) [[unlikely]] {
                            win_m.rec->faulted.store(true, std::memory_order_release);
                            win_m.rec->active.store(false, std::memory_order_release);
                            plan->any_disabled.store(1, std::memory_order_release);
                            cold_funcs[func_idx].fault_count.fetch_add(1, std::memory_order_relaxed);
                            disable_faulted(func_idx, win_m.owner, win.handle, "override");
                            if (orig_ctx.called) {
                                frame->rax = orig_ctx.saved_rax;
                                std::memcpy(frame->xmm0r, &orig_ctx.saved_xmm0r, sizeof(frame->xmm0r));
                                orig_rc = orig_ctx.orig_rc;
                            } else {
                                call.flags |= KILN_GF_CALL_ORIG_CALLED;
                                orig_rc = run_original(func_idx, fake, frame, orig_mode, direct_target, hf.stack_args);
                            }
                        } else if (orig_ctx.called) {
                            orig_rc = orig_ctx.orig_rc;
                        }
                        if constexpr (community) {
                            // Complete subscriber fault handling before propagating the
                            // original unwind. Both failures can occur in one invocation.
                            if (trace->unwind) std::rethrow_exception(std::exchange(trace->unwind, {}));
                        }
                    } else {
                        orig_rc = run_original(func_idx, fake, frame, orig_mode, direct_target, hf.stack_args);
                    }
                }
            }
            run_after(false);
        }

        // 4. OBSERVE: priority DESC, seq ASC on a read-only snapshot copy of *frame.
        if (plan->observe_n > 0) {
            run_observe_phase<Scalar>(func_idx, hf, plan, frame, call, filter_priority, below_priority,
                orig_mode == OrigMode::LiveHook && !fake && orig_rc == KILN_OK &&
                !(call.flags & (KILN_GF_CALL_CANCELLED | KILN_GF_CALL_OVERRIDDEN)));
        }

        return orig_rc;
    }

    KILN_GF_NOINLINE void dispatch_tap_shadow(uint32_t func_idx, uint32_t flat_tap_idx, const TapPlan* plan,
                                              const HotTapSub& sub, const TapSubMeta& meta, uint64_t wmask,
                                              KilnRegisters* regs, uintptr_t caller) {
        if (sub.mode == KILN_GF_TAP_OBSERVE) {
            KilnRegisters snap = *regs;
            if (!invoke_tap(sub.fn, &snap, caller, sub.user, sub.account)) [[unlikely]] {
                handle_tap_fault(func_idx, flat_tap_idx, plan, meta, sub.mode);
            }
        } else {
            KilnRegisters work = *regs;
            if (!invoke_tap(sub.fn, &work, caller, sub.user, sub.account)) [[unlikely]] {
                handle_tap_fault(func_idx, flat_tap_idx, plan, meta, sub.mode);
            } else {
                apply_reg_write_mask(regs, work, wmask);
            }
        }
    }

    KILN_GF_NOINLINE void dispatch_tap_live_no_ebr(HotTap& ht, uint32_t flat_tap_idx, KilnRegisters* regs) {
        std::shared_ptr<const TapPlan> pinned_plan;
        {
            std::lock_guard l(mu);
            pinned_plan = cold_taps[flat_tap_idx].plan;
        }
        const TapPlan* plan = pinned_plan.get();
        if (plan->count == 0) return;
        const uintptr_t caller = plan->needs_caller ? resolve_live_tap_caller_slow(ht) : 0;
        dispatch_tap_with_plan(ht, flat_tap_idx, plan, regs, caller);
    }

    void dispatch_tap_live(HotTap& ht, uint32_t flat_tap_idx, KilnRegisters* regs) {
        ebr::ReadGuard guard;
        if (!guard.active()) [[unlikely]] {
            dispatch_tap_live_no_ebr(ht, flat_tap_idx, regs);
            return;
        }
        const TapPlan* plan = ht.plan_raw.load(ebr::kGuardedLoad);
        if (plan->count == 0) [[unlikely]] return;
        const uintptr_t caller = plan->needs_caller ? resolve_live_tap_caller_slow(ht) : 0;
        dispatch_tap_with_plan(ht, flat_tap_idx, plan, regs, caller);
    }

    KILN_GF_NOINLINE void dispatch_tap_hot_no_ebr(HotTap& ht, uint32_t flat_tap_idx, KilnRegisters* regs,
                                                  uintptr_t caller) {
        std::shared_ptr<const TapPlan> pinned_plan;
        {
            std::lock_guard l(mu);
            pinned_plan = cold_taps[flat_tap_idx].plan;
        }
        dispatch_tap_with_plan(ht, flat_tap_idx, pinned_plan.get(), regs, caller);
    }

    void dispatch_tap_hot(HotTap& ht, uint32_t flat_tap_idx, KilnRegisters* regs, uintptr_t caller) {
        ebr::ReadGuard guard;
        if (!guard.active()) [[unlikely]] {
            dispatch_tap_hot_no_ebr(ht, flat_tap_idx, regs, caller);
            return;
        }
        const TapPlan* plan = ht.plan_raw.load(ebr::kGuardedLoad);
        dispatch_tap_with_plan(ht, flat_tap_idx, plan, regs, caller);
    }

    template<typename Scalar = void>
    void dispatch_tap_with_plan(HotTap& ht, uint32_t flat_tap_idx, const TapPlan* plan, KilnRegisters* regs,
                                 uintptr_t caller) {
        const uint32_t n = plan->count;
        const HotTapSub* subs = plan->subs.get();
        const TapSubMeta* meta = plan->meta.get();
        const uint64_t wmask = ht.write_mask;
        const uint32_t func_idx = ht.func_idx;

        for (uint32_t i = 0; i < n; ++i) {
            if (!tap_sub_is_active(ht, plan, meta[i])) [[unlikely]] continue;
            const HotTapSub& sub = subs[i];
            if constexpr (!std::is_void_v<Scalar>) {
                // Only this host adapter receives a typed copy. Preserve the v1
                // fault path, mode and mask. No subscriber gets register access
                // or a trusted-owner flag. Timed records use the ordinary guard.
                if (!sub.account && sub.fn == Scalar::visit) {
                    auto amount = static_cast<uint32_t>(regs->rdx);
                    if (!Scalar::visit_copy(sub.user, {static_cast<uint32_t>(regs->rcx), amount}, amount)) [[unlikely]] {
                        handle_tap_fault(func_idx, flat_tap_idx, plan, meta[i], sub.mode);
                    } else if (sub.mode == KILN_GF_TAP_MODIFY && (wmask & KILN_GF_REG_RDX)) {
                        regs->rdx = amount;
                    }
                    continue;
                }
            }
            if ((sub.flags & kHotTapTypedIsolated) != 0) {
                // Trusted Kiln typed tap handler (const Event / stack-buffered ModifyEvent): zero 408B copy, no stack canary!
                if (!invoke_tap(sub.fn, regs, caller, sub.user, sub.account)) [[unlikely]] {
                    handle_tap_fault(func_idx, flat_tap_idx, plan, meta[i], sub.mode);
                }
            } else {
                dispatch_tap_shadow(func_idx, flat_tap_idx, plan, sub, meta[i], wmask, regs, caller);
            }
        }
    }

    KILN_GF_NOINLINE KilnResult call_with_fake_slow(uint32_t func_idx, KilnCallFrame* frame, bool* ran) {
        *ran = false;
        const HotFunc& hf = hot_funcs[func_idx];
        ebr::ReadGuard guard;
        std::shared_ptr<FakeRecord> pinned;
        const FakeRecord* fake = nullptr;
        if (guard.active()) {
            fake = hf.fake_raw.load(ebr::kGuardedLoad);
        } else {
            std::lock_guard l(mu);
            pinned = cold_funcs[func_idx].fake;
            fake = pinned.get();
        }
        if (fake && fake->fn) {
            *ran = true;
            count_call(func_idx);
            return fake->fn(frame, fake->user);
        }
        return KILN_OK;
    }

    KILN_GF_NOINLINE bool has_downstream_subs_slow(uint32_t func_idx, int32_t below_priority) noexcept {
        const HotFunc& hf = hot_funcs[func_idx];
        ebr::ReadGuard guard;
        std::shared_ptr<const EntryPlan> pinned;
        const EntryPlan* plan = nullptr;
        if (guard.active()) [[likely]] {
            plan = hf.plan_raw.load(ebr::kGuardedLoad);
        } else {
            std::lock_guard l(mu);
            pinned = cold_funcs[func_idx].plan;
            plan = pinned.get();
        }
        return plan && plan->total_n > 0 && plan->min_priority < below_priority;
    }

    KILN_GF_NOINLINE uintptr_t ensure_func_resolved_noexcept(uint32_t func_idx) noexcept {
        try {
            return ensure_func_resolved(func_idx);
        } catch (...) {
            return 0;
        }
    }
};

// ---- Construction / Destruction -------------------------------------------------------------------------------------

GameFunctionsCore::GameFunctionsCore(const Env& env)
    : GameFunctionsCore(env, functions_schema::kFunctions, functions_schema::kFunctionCount, functions_schema::kSigs) {}

GameFunctionsCore::GameFunctionsCore(const Env& env, const functions_schema::FuncDesc* funcs, size_t count,
                                     const KilnSig* sigs)
    : impl_(std::make_unique<Impl>()) {
    ebr::ensure_asymmetric_init();
    impl_->owner_core = this;
    impl_->env = env;
    if (!funcs) count = 0;
    impl_->num_funcs = count;

    size_t total_taps = 0;
    for (size_t i = 0; i < count; ++i) {
        total_taps += (funcs[i].taps ? funcs[i].tap_count : 0u);
    }
    impl_->num_taps = total_taps;
    size_t total_calls = 0;
    for (size_t i = 0; i < count; ++i) total_calls += funcs[i].calls ? funcs[i].call_count : 0u;
    impl_->calls.reserve(total_calls);
    if (count > 0) {
        impl_->hot_funcs = std::make_unique<Impl::HotFunc[]>(count);
        impl_->cold_funcs = std::make_unique<Impl::ColdFunc[]>(count);
    }
    if (total_taps > 0) {
        impl_->hot_taps = std::make_unique<Impl::HotTap[]>(total_taps);
        impl_->cold_taps = std::make_unique<Impl::ColdTap[]>(total_taps);
    }

    // Track dominant high-16-bit prefix to build a dense O(1) flat LUT even when tests mix sparse prefixes.
    std::unordered_map<uint16_t, uint32_t> prefix_counts;
    uint32_t min_all = std::numeric_limits<uint32_t>::max();
    uint32_t max_all = 0;
    uint32_t non_zero_sids = 0;

    uint32_t tap_cursor = 0;
    for (size_t i = 0; i < count; ++i) {
        const auto& fd = funcs[i];
        Impl::HotFunc& hf = impl_->hot_funcs[i];
        Impl::ColdFunc& cf = impl_->cold_funcs[i];
        const uint32_t fi = static_cast<uint32_t>(i);

        cf.desc = fd;
        Impl::compute_fp_shape(fd, sigs ? &sigs[i] : nullptr, cf.has_fp_args, cf.has_fp_ret);
        cf.id = safe_cstr(fd.id);
        cf.display_name = safe_cstr(fd.display_name);
        cf.symbol = safe_cstr(fd.symbol);
        cf.capability = safe_cstr(fd.capability);

        const bool this_side = side_matches(impl_->env.side, fd.side);
        hf.core = this;
        hf.plan_raw.store(cf.plan.get(), std::memory_order_relaxed);
        hf.stable_id = fd.stable_id;
        hf.modes = static_cast<uint8_t>(fd.modes);
        hf.stack_args = static_cast<uint8_t>(fd.stack_args);
        const bool check_thread =
            impl_->env.on_thread != nullptr && fd.thread < 32u && ((impl_->env.checked_thread_mask & (1u << fd.thread)) != 0);
        hf.thread = check_thread ? static_cast<uint8_t>(fd.thread) : static_cast<uint8_t>(KILN_GF_THREAD_ANY);
        hf.stability = static_cast<uint8_t>(fd.stability);
        hf.side_ok = this_side ? 1u : 0u;
        hf.has_cap = cf.capability.empty() ? 0u : 1u;

        if (!cf.id.empty()) impl_->by_id.emplace(cf.id, fi);
        if (!cf.symbol.empty()) {
            auto [it, inserted] = impl_->by_symbol.emplace(cf.symbol, fi);
            if (!inserted && this_side && !impl_->hot_funcs[it->second].side_ok) {
                it->second = fi;
            }
        }
        if (fd.stable_id != 0) {
            ++non_zero_sids;
            if (fd.stable_id < min_all) min_all = fd.stable_id;
            if (fd.stable_id > max_all) max_all = fd.stable_id;
            ++prefix_counts[static_cast<uint16_t>(fd.stable_id >> 16)];
        }

        cf.call_offset = static_cast<uint32_t>(impl_->calls.size());
        cf.call_count = fd.calls ? fd.call_count : 0u;
        for (uint32_t ci = 0; ci < cf.call_count; ++ci) {
            const functions_schema::CallDesc& cd = fd.calls[ci];
            Impl::ColdCall cc;
            cc.desc = cd;
            cc.func_idx = fi;
            cc.name = cf.id + "#" + safe_cstr(cd.name);
            cc.display_name = safe_cstr(cd.display_name);
            cc.symbol = safe_cstr(cd.symbol);
            cc.capability = safe_cstr(cd.capability);
            if (cc.capability.empty()) cc.capability = cf.capability;
            cc.side_ok = this_side && side_matches(impl_->env.side, cd.sides ? cd.sides : fd.side);
            impl_->call_by_name.emplace(cc.name, static_cast<uint32_t>(impl_->calls.size()));
            impl_->calls.push_back(std::move(cc));
        }

        const uint32_t tcount = fd.taps ? fd.tap_count : 0u;
        cf.tap_offset = tap_cursor;
        cf.tap_count = tcount;
        for (uint32_t ti = 0; ti < tcount; ++ti) {
            const auto& td = fd.taps[ti];
            const uint32_t flat = tap_cursor++;
            Impl::HotTap& ht = impl_->hot_taps[flat];
            Impl::ColdTap& ct = impl_->cold_taps[flat];
            ct.desc = td;
            ct.name = safe_cstr(td.name);
            ct.symbol = safe_cstr(td.symbol);
            ct.capability = safe_cstr(td.capability);
            if (ct.capability.empty()) ct.capability = cf.capability;

            ht.core = this;
            ht.plan_raw.store(ct.plan.get(), std::memory_order_relaxed);
            ht.write_mask = td.write_mask;
            ht.func_idx = fi;
            ht.tap_idx = ti;
            ht.side_ok = this_side ? 1u : 0u;
            ht.has_cap = ct.capability.empty() ? 0u : 1u;

            if (!ct.symbol.empty()) {
                auto [tit, tinserted] = impl_->tap_by_symbol.emplace(ct.symbol, std::make_pair(fi, ti));
                if (!tinserted && this_side && !impl_->hot_funcs[tit->second.first].side_ok) {
                    tit->second = std::make_pair(fi, ti);
                }
            }
        }
    }

    // Build flat O(1) LUT.
    if (non_zero_sids > 0) {
        uint32_t lut_min = min_all;
        uint32_t lut_max = max_all;
        const uint64_t total_span = static_cast<uint64_t>(max_all) - static_cast<uint64_t>(min_all) + 1ull;
        if (total_span > kMaxLutSpan) {
            // Choose the dominant 16-bit prefix cluster so production/dense IDs always land in the flat LUT.
            uint16_t best_pfx = 0;
            uint32_t best_cnt = 0;
            for (const auto& [pfx, cnt] : prefix_counts) {
                if (cnt > best_cnt) {
                    best_cnt = cnt;
                    best_pfx = pfx;
                }
            }
            lut_min = std::numeric_limits<uint32_t>::max();
            lut_max = 0;
            for (size_t i = 0; i < count; ++i) {
                const uint32_t sid = impl_->hot_funcs[i].stable_id;
                if (sid != 0 && static_cast<uint16_t>(sid >> 16) == best_pfx) {
                    if (sid < lut_min) lut_min = sid;
                    if (sid > lut_max) lut_max = sid;
                }
            }
        }
        const uint64_t span = (lut_max >= lut_min)
                                  ? (static_cast<uint64_t>(lut_max) - static_cast<uint64_t>(lut_min) + 1ull)
                                  : 0ull;
        if (span > 0 && span <= kMaxLutSpan) {
            impl_->lut_min_sid = lut_min;
            impl_->lut_span = static_cast<uint32_t>(span);
            impl_->fast_idx = std::make_unique<uint32_t[]>(impl_->lut_span);
            std::fill_n(impl_->fast_idx.get(), impl_->lut_span, kNoIndex);
        }
        for (size_t i = 0; i < count; ++i) {
            const uint32_t sid = impl_->hot_funcs[i].stable_id;
            if (sid == 0) continue;
            const uint32_t fi = static_cast<uint32_t>(i);
            const uint32_t off = sid - impl_->lut_min_sid;
            if (off < impl_->lut_span) {
                if (impl_->fast_idx[off] == kNoIndex) impl_->fast_idx[off] = fi;
            } else {
                impl_->sparse_by_stable_id.emplace(sid, fi);
            }
        }
    }

    refresh_resolution();
}

GameFunctionsCore::~GameFunctionsCore() {
    GameFunctionsCore* expected = this;
    g_bound_core.compare_exchange_strong(expected, nullptr, std::memory_order_acq_rel);
    std::vector<std::shared_ptr<DynamicEntry>> dying;
    std::vector<std::shared_ptr<SubRecord>> dropped_subs;
    {
        std::lock_guard l(impl_->mu);
        dying = std::move(impl_->dyn_list);
        impl_->dyn_list.clear();
        impl_->dyn_by_stable.clear();
        impl_->dyn_by_id.clear();
        impl_->dyn_count.store(0u, std::memory_order_release);
        for (auto& e : dying) {
            e->frozen.store(true, std::memory_order_release);
            e->retired.store(true, std::memory_order_release);
            e->state_fast.store(KILN_GF_STATE_UNAVAILABLE, std::memory_order_release);
            for (auto& s : e->native_subs) {
                s->active.store(false, std::memory_order_release);
                impl_->handles.erase(s->handle);
                dropped_subs.push_back(std::move(s));
            }
            e->native_subs.clear();
        }
    }
    dropped_subs.clear();
    dying.clear();
    ebr::reclaim();
}

void GameFunctionsCore::refresh_resolution() {
    if (!impl_->env.resolve_symbol) return;

    struct Pending {
        bool is_tap = false;
        uint32_t idx = 0;  // func_idx or flat_tap_idx
        std::string symbol;
    };
    std::vector<Pending> todo;
    {
        std::lock_guard l(impl_->mu);
        for (uint32_t i = 0; i < impl_->num_funcs; ++i) {
            auto& cf = impl_->cold_funcs[i];
            // an explicit refresh retries every miss, even at an unchanged feature_version
            cf.resolve_miss_epoch.store(0, std::memory_order_release);
            for (uint32_t t = 0; t < cf.tap_count; ++t)
                impl_->cold_taps[cf.tap_offset + t].resolve_miss_epoch.store(0, std::memory_order_release);
            if (!impl_->hot_funcs[i].side_ok) continue;
            if (cf.address == 0 && !cf.symbol.empty()) todo.push_back({false, i, cf.symbol});
            for (uint32_t t = 0; t < cf.tap_count; ++t) {
                const uint32_t flat = cf.tap_offset + t;
                const auto& ct = impl_->cold_taps[flat];
                if (ct.address == 0 && !ct.symbol.empty()) todo.push_back({true, flat, ct.symbol});
            }
        }
    }
    if (todo.empty()) return;

    std::vector<std::pair<Pending, uintptr_t>> resolved;
    resolved.reserve(todo.size());
    for (const auto& item : todo) {
        uintptr_t addr = 0;
        if (impl_->env.resolve_symbol(impl_->env.ctx, item.symbol, &addr) && addr != 0) {
            resolved.emplace_back(item, addr);
        }
    }
    if (resolved.empty()) return;

    std::lock_guard l(impl_->mu);
    for (const auto& [item, addr] : resolved) {
        const uintptr_t rva = compute_rva(addr, impl_->env.image_base, impl_->env.image_size);
        if (!item.is_tap) {
            auto& hf = impl_->hot_funcs[item.idx];
            auto& cf = impl_->cold_funcs[item.idx];
            if (cf.address == 0) {
                cf.address = addr;
                cf.rva = rva;
                hf.address_fast.store(addr, std::memory_order_release);
            }
        } else {
            auto& ht = impl_->hot_taps[item.idx];
            auto& ct = impl_->cold_taps[item.idx];
            if (ct.address == 0) {
                ct.address = addr;
                ct.rva = rva;
                ht.address_fast.store(addr, std::memory_order_release);
            }
        }
    }
}

// ---- Lookup & Enumeration -------------------------------------------------------------------------------------------

KilnResult GameFunctionsCore::find(KilnStr id, KilnGameFuncInfo* out) {
    if (!out || out->size < sizeof(KilnGameFuncInfo) || !str_valid(id) || id.len == 0)
        return KILN_ERR_INVALID_ARGUMENT;
    const std::string key(sv(id));
    const auto it = impl_->by_id.find(key);
    if (it != impl_->by_id.end()) {
        impl_->fill_func_info(it->second, out);
        return KILN_OK;
    }
    if (impl_->dyn_count.load(std::memory_order_acquire) == 0) return KILN_ERR_NOT_FOUND;
    std::shared_ptr<DynamicEntry> dyn;
    uint32_t st = KILN_GF_STATE_UNAVAILABLE, sub_cnt = 0, ov_cnt = 0, conf_cnt = 0;
    {
        std::lock_guard l(impl_->mu);
        const auto dit = impl_->dyn_by_id.find(key);
        if (dit == impl_->dyn_by_id.end()) return KILN_ERR_NOT_FOUND;
        dyn = dit->second;
        st = dyn->summary_state;
        sub_cnt = dyn->subscriber_count;
        ov_cnt = dyn->override_count;
        conf_cnt = dyn->conflict_count;
    }
    const bool alive = impl_->owner_is_alive(dyn->provider_owner);
    Impl::fill_dynamic_info_snapshot(*dyn, st, sub_cnt, ov_cnt, conf_cnt, alive, out);
    return KILN_OK;
}

KilnResult GameFunctionsCore::find_by_symbol(KilnStr symbol, KilnGameFuncInfo* out) {
    if (!out || out->size < sizeof(KilnGameFuncInfo) || !str_valid(symbol) || symbol.len == 0)
        return KILN_ERR_INVALID_ARGUMENT;
    const auto it = impl_->by_symbol.find(std::string(sv(symbol)));
    if (it == impl_->by_symbol.end()) return KILN_ERR_NOT_FOUND;
    impl_->fill_func_info(it->second, out);
    return KILN_OK;
}

KilnResult GameFunctionsCore::info(uint32_t stable_id, KilnGameFuncInfo* out) {
    if (!out || out->size < sizeof(KilnGameFuncInfo)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t idx = impl_->find_func_idx(stable_id);
    if (idx != kNoIndex) {
        impl_->fill_func_info(idx, out);
        return KILN_OK;
    }
    if (impl_->dyn_count.load(std::memory_order_acquire) == 0) return KILN_ERR_NOT_FOUND;
    std::shared_ptr<DynamicEntry> dyn;
    uint32_t st = KILN_GF_STATE_UNAVAILABLE, sub_cnt = 0, ov_cnt = 0, conf_cnt = 0;
    {
        std::lock_guard l(impl_->mu);
        const auto dit = impl_->dyn_by_stable.find(stable_id);
        if (dit == impl_->dyn_by_stable.end()) return KILN_ERR_NOT_FOUND;
        dyn = dit->second;
        st = dyn->summary_state;
        sub_cnt = dyn->subscriber_count;
        ov_cnt = dyn->override_count;
        conf_cnt = dyn->conflict_count;
    }
    const bool alive = impl_->owner_is_alive(dyn->provider_owner);
    Impl::fill_dynamic_info_snapshot(*dyn, st, sub_cnt, ov_cnt, conf_cnt, alive, out);
    return KILN_OK;
}

uint32_t GameFunctionsCore::count() const noexcept {
    return static_cast<uint32_t>(impl_->num_funcs) + impl_->dyn_count.load(std::memory_order_acquire);
}

KilnResult GameFunctionsCore::at(uint32_t index, KilnGameFuncInfo* out) {
    if (!out || out->size < sizeof(KilnGameFuncInfo)) return KILN_ERR_INVALID_ARGUMENT;
    if (index < impl_->num_funcs) {
        impl_->fill_func_info(index, out);
        return KILN_OK;
    }
    if (impl_->dyn_count.load(std::memory_order_acquire) == 0) return KILN_ERR_NOT_FOUND;
    const size_t di = static_cast<size_t>(index) - impl_->num_funcs;
    std::shared_ptr<DynamicEntry> dyn;
    uint32_t st = KILN_GF_STATE_UNAVAILABLE, sub_cnt = 0, ov_cnt = 0, conf_cnt = 0;
    {
        std::lock_guard l(impl_->mu);
        if (di >= impl_->dyn_list.size()) return KILN_ERR_NOT_FOUND;
        dyn = impl_->dyn_list[di];
        st = dyn->summary_state;
        sub_cnt = dyn->subscriber_count;
        ov_cnt = dyn->override_count;
        conf_cnt = dyn->conflict_count;
    }
    const bool alive = impl_->owner_is_alive(dyn->provider_owner);
    Impl::fill_dynamic_info_snapshot(*dyn, st, sub_cnt, ov_cnt, conf_cnt, alive, out);
    return KILN_OK;
}

KilnResult GameFunctionsCore::tap_info(uint32_t stable_id, uint32_t tap_index, KilnGameFuncTapInfo* out) {
    if (!out || out->size < sizeof(KilnGameFuncTapInfo)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t idx = impl_->find_func_idx(stable_id);
    if (idx == kNoIndex) return KILN_ERR_NOT_FOUND;
    if (tap_index >= impl_->cold_funcs[idx].tap_count) return KILN_ERR_NOT_FOUND;
    impl_->fill_tap_info(idx, tap_index, out);
    return KILN_OK;
}

uint32_t GameFunctionsCore::state(uint32_t stable_id) const noexcept {
    const uint32_t idx = impl_->find_func_idx(stable_id);
    if (idx == kNoIndex) {
        return impl_->dyn_count.load(std::memory_order_acquire) != 0 ? impl_->dyn_state_slow(stable_id)
                                                                     : KILN_GF_STATE_UNRESOLVED;
    }
    try {
        return impl_->func_state_fast(idx);
    } catch (...) {
        return KILN_GF_STATE_UNRESOLVED;
    }
}

uint32_t GameFunctionsCore::tap_state(uint32_t stable_id, uint32_t tap_index) const noexcept {
    const uint32_t idx = impl_->find_func_idx(stable_id);
    if (idx == kNoIndex) return KILN_GF_STATE_UNRESOLVED;
    const auto& cf = impl_->cold_funcs[idx];
    if (tap_index >= cf.tap_count) return KILN_GF_STATE_UNRESOLVED;
    try {
        return impl_->tap_state_fast(cf.tap_offset + tap_index);
    } catch (...) {
        return KILN_GF_STATE_UNRESOLVED;
    }
}

bool GameFunctionsCore::ebr_asymmetric() noexcept {
    ebr::ensure_asymmetric_init();
    return ebr::use_asymmetric();
}

void GameFunctionsCore::ebr_force_symmetric_for_test() noexcept {
    ebr::ensure_asymmetric_init();
    ebr::force_symmetric();
}

// The address whenever state() reports RESOLVED or HOOKED (what is_resolved() + address_of() give), else 0.
uintptr_t GameFunctionsCore::address(uint32_t stable_id) const noexcept {
    const uint32_t idx = impl_->find_func_idx(stable_id);
    if (idx == kNoIndex) return 0;
    const auto& hf = impl_->hot_funcs[idx];
    if (!hf.side_ok) return 0;
    if (hf.hook_handle.load(std::memory_order_acquire) != 0) return hf.address_fast.load(std::memory_order_acquire);
    try {
        if (!impl_->func_capability_enabled(idx)) return 0;
    } catch (...) {
        return 0;
    }
    return hf.address_fast.load(std::memory_order_acquire);
}

uintptr_t GameFunctionsCore::tap_address(uint32_t stable_id, uint32_t tap_index) const noexcept {
    const uint32_t idx = impl_->find_func_idx(stable_id);
    if (idx == kNoIndex) return 0;
    const auto& cf = impl_->cold_funcs[idx];
    if (tap_index >= cf.tap_count) return 0;
    const uint32_t flat = cf.tap_offset + tap_index;
    const auto& ht = impl_->hot_taps[flat];
    if (!ht.side_ok) return 0;
    if (ht.hook_handle.load(std::memory_order_acquire) != 0) return ht.address_fast.load(std::memory_order_acquire);
    try {
        if (!impl_->tap_capability_enabled(flat)) return 0;
    } catch (...) {
        return 0;
    }
    return ht.address_fast.load(std::memory_order_acquire);
}

// ---- Subscriptions & Multiplexing -----------------------------------------------------------------------------------

bool GameFunctionsCore::observer_available(uint32_t id) const noexcept {
    try {
        const auto idx = impl_->find_func_idx(id);
        const auto& env = impl_->env;
        if (idx == kNoIndex || env.side != KILN_SIDE_SERVER || !env.on_thread ||
            !env.install_entry_hook || !env.call_original_frame || !env.feature_on ||
            (!env.owner_access && !env.owner_alive)) return false;
        const auto& hf = impl_->hot_funcs[idx];
        const auto& cf = impl_->cold_funcs[idx];
        return hf.side_ok && hf.has_cap && hf.stability == KILN_GF_STABILITY_ADVANCED &&
               hf.thread == KILN_GF_THREAD_SERVER_TICK && (hf.modes & KILN_GF_MODE_OBSERVE) &&
               (!hf.hook_handle.load(std::memory_order_acquire) || cf.checked_entry.load(std::memory_order_acquire)) &&
               !hf.fake_raw.load(std::memory_order_acquire) && impl_->func_capability_enabled(idx) &&
               impl_->ensure_func_resolved(idx) != 0;
    } catch (...) { return false; }
}

bool GameFunctionsCore::has_observer(uint32_t id, KilnOwner owner, KilnHandle ticket, KilnGameFuncFn fn) const noexcept {
    if (!owner || !ticket || !fn) return false;
    try {
        const auto index = impl_->find_func_idx(id);
        if (index == kNoIndex) return false;
        const auto& hf = impl_->hot_funcs[index];
        if (!hf.hook_handle.load(std::memory_order_acquire)) return false;
        ebr::ReadGuard guard;
        std::shared_ptr<const EntryPlan> pinned;
        const EntryPlan* plan;
        if (guard.active()) {
            plan = hf.plan_raw.load(ebr::kGuardedLoad);
        } else {
            std::lock_guard l(impl_->mu);
            pinned = impl_->cold_funcs[index].plan;
            plan = pinned.get();
        }
        const auto& rows = plan->projections;
        const auto it = std::lower_bound(rows.begin(), rows.end(), ticket,
                                         [](auto row, auto value) { return row->handle < value; });
        if (it == rows.end()) return false;
        const auto* sub = *it;
        return sub->handle == ticket && sub->owner == owner && sub->fn == fn &&
               sub->phase == KILN_GF_PHASE_OBSERVE && sub->active.load(std::memory_order_acquire) &&
               !sub->faulted.load(std::memory_order_acquire);
    } catch (...) { return false; }
}

bool GameFunctionsCore::observer_ready(uint32_t id, KilnOwner owner, KilnHandle ticket, KilnGameFuncFn fn) const noexcept {
    try {
        return observer_available(id) && impl_->owner_is_alive(owner) && has_observer(id, owner, ticket, fn);
    } catch (...) { return false; }
}

void GameFunctionsCore::close_observer(uint32_t id, KilnOwner owner, KilnHandle ticket, KilnGameFuncFn fn) noexcept {
    // Tickets are never rebound. Teardown remains possible after a capability withdrawal.
    try { if (has_observer(id, owner, ticket, fn)) unsubscribe(ticket); } catch (...) {}
}

void GameFunctionsCore::observer_fault(uint32_t id, KilnOwner owner, KilnHandle ticket, KilnGameFuncFn fn) noexcept {
    try {
        if (has_observer(id, owner, ticket, fn))
            impl_->disable_faulted(impl_->find_func_idx(id), owner, ticket, "observe");
    } catch (...) { close_observer(id, owner, ticket, fn); }
}

KilnResult GameFunctionsCore::subscribe_observer(KilnOwner owner, const KilnGameFuncSubDesc* desc,
                                                 KilnGameFuncFn fn, void* user, KilnHandle* out) {
    if (!owner || !out || !user || !desc || desc->size != sizeof(*desc) || !desc->destroy_user ||
        !desc->on_disabled || desc->phase != KILN_GF_PHASE_OBSERVE ||
        desc->flags != KILN_GF_SUB_CHECKED) return KILN_ERR_INVALID_ARGUMENT;
    if (!observer_available(desc->func_id)) return KILN_ERR_UNAVAILABLE;
    *out = 0;
    try {
        return subscribe_impl(owner, desc, fn, user, out, true);
    } catch (...) {
        // A published plan owns its callback, including when retiring the old
        // plan or an advisory notification throws. Never free its cookie twice.
        if (*out) return KILN_OK;
        throw;
    }
}

KilnResult GameFunctionsCore::subscribe(KilnOwner owner, const KilnGameFuncSubDesc* desc, KilnGameFuncFn fn,
                                        void* user, KilnHandle* out) {
    return subscribe_impl(owner, desc, fn, user, out, false);
}

KilnResult GameFunctionsCore::subscribe_impl(KilnOwner owner, const KilnGameFuncSubDesc* desc, KilnGameFuncFn fn,
                                             void* user, KilnHandle* out, bool catalog) {
    if (!desc || desc->size < offsetof(KilnGameFuncSubDesc, on_disabled) || !fn || !str_valid(desc->label))
        return KILN_ERR_INVALID_ARGUMENT;
    const KilnGameFuncDisabledFn on_disabled =
        desc->size >= offsetof(KilnGameFuncSubDesc, on_disabled) + sizeof(desc->on_disabled) ? desc->on_disabled
                                                                                            : nullptr;
    if ((desc->flags & ~kKnownSubFlags) != 0) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t req_mode = phase_required_mode(desc->phase);
    if (req_mode == 0u) return KILN_ERR_INVALID_ARGUMENT;

    const OwnerAccess oa = impl_->check_owner_access(owner);
    if (!oa.alive) return KILN_ERR_REVOKED;

    const uint32_t func_idx = impl_->find_func_idx(desc->func_id);
    if (func_idx == kNoIndex) {
        if (catalog || impl_->dyn_count.load(std::memory_order_acquire) == 0) return KILN_ERR_NOT_FOUND;
        std::shared_ptr<DynamicEntry> dyn;
        {
            std::lock_guard l(impl_->mu);
            const auto dit = impl_->dyn_by_stable.find(desc->func_id);
            if (dit == impl_->dyn_by_stable.end()) return KILN_ERR_NOT_FOUND;
            dyn = dit->second;
        }
        if (dyn->retired.load(std::memory_order_acquire) || dyn->frozen.load(std::memory_order_acquire))
            return KILN_ERR_UNAVAILABLE;
        if (!impl_->owner_is_alive(dyn->provider_owner)) {
            dyn->frozen.store(true, std::memory_order_release);
            dyn->state_fast.store(KILN_GF_STATE_UNAVAILABLE, std::memory_order_release);
            return KILN_ERR_UNAVAILABLE;
        }
        if (!dyn->side_ok) return KILN_GF_ERR_WRONG_SIDE;
        if ((dyn->dyn_flags & KILN_GF_DYN_NATIVE_CALLABLE) == 0) return KILN_GF_ERR_INCOMPATIBLE_SIGNATURE;
        if (!dyn->on_sub) return KILN_ERR_UNAVAILABLE;
        if ((dyn->modes & req_mode) == 0) return KILN_GF_ERR_MODE_DENIED;
        const uint32_t cur_state = dyn->state_fast.load(std::memory_order_acquire);
        if (cur_state != KILN_GF_STATE_RESOLVED && cur_state != KILN_GF_STATE_HOOKED)
            return KILN_ERR_UNAVAILABLE;

        const bool adv_mod = ((desc->flags & KILN_GF_SUB_ADVANCED_MOD) != 0) || oa.advanced_mod;
        const bool boundary =
            desc->priority == kEngineBoundary && !adv_mod &&
            (owner == 0 || !impl_->env.owner_may_alias || impl_->env.owner_may_alias(impl_->env.ctx, owner));
        const std::string owner_label = impl_->name_of_owner(owner);
        const std::string sub_label = desc->label.len ? std::string(sv(desc->label)) : dyn->id;

        auto rec = std::make_shared<SubRecord>();
        rec->owner = owner;
        rec->phase = desc->phase;
        rec->priority = desc->priority;
        rec->boundary = boundary;
        rec->needs_caller = (desc->flags & KILN_GF_SUB_NO_CALLER) == 0;
        rec->owner_name = owner_label;
        rec->label = sub_label;
        rec->fn = fn;
        rec->user = user;
        rec->destroy_user = desc->destroy_user;
        rec->on_disabled = on_disabled;

        KilnHandle handle = 0;
        uint64_t seq = 0;
        {
            std::lock_guard l(impl_->mu);
            if (dyn->retired.load(std::memory_order_acquire) || dyn->frozen.load(std::memory_order_acquire)) {
                rec->destroy_user = nullptr;
                return KILN_ERR_UNAVAILABLE;
            }
            handle = impl_->next_handle++;
            seq = impl_->next_seq++;
            rec->handle = handle;
            rec->seq = seq;
            dyn->native_subs.push_back(rec);
            try {
                impl_->handles.emplace(
                    handle, HandleEntry{HandleKind::DynamicEntry, 0, 0, dyn->stable_id, dyn->generation});
            } catch (...) {
                dyn->native_subs.pop_back();
                rec->destroy_user = nullptr;
                throw;
            }
        }

        // Admit into the host-owned single ordered subscription plan outside core locks.
        KilnResult hrc = KILN_ERR_UNAVAILABLE;
        try {
            hrc = dyn->on_sub(dyn->host_ctx, dyn->generation, handle, owner, desc->phase, desc->priority,
                              boundary ? 1u : 0u, seq, KilnStr{owner_label.data(), owner_label.size()},
                              KilnStr{sub_label.data(), sub_label.size()});
        } catch (...) {
            hrc = KILN_ERR_INTERNAL;
        }
        if (hrc != KILN_OK) {
            std::lock_guard l(impl_->mu);
            rec->active.store(false, std::memory_order_release);
            rec->destroy_user = nullptr;  // failed subscribe never takes ownership of caller's user data
            impl_->handles.erase(handle);
            auto it = std::find_if(dyn->native_subs.begin(), dyn->native_subs.end(),
                                   [handle](const auto& s) { return s->handle == handle; });
            if (it != dyn->native_subs.end()) dyn->native_subs.erase(it);
            return hrc;
        }

        // Verify neither subscriber nor dynamic entry died while on_sub ran outside mu.
        const bool owner_still_alive = impl_->owner_is_alive(owner);
        bool committed = false;
        {
            std::lock_guard l(impl_->mu);
            if (owner_still_alive && !dyn->retired.load(std::memory_order_acquire) &&
                !dyn->frozen.load(std::memory_order_acquire) && rec->active.load(std::memory_order_acquire)) {
                committed = true;
            } else {
                rec->active.store(false, std::memory_order_release);
                impl_->handles.erase(handle);
                auto it = std::find_if(dyn->native_subs.begin(), dyn->native_subs.end(),
                                       [handle](const auto& s) { return s->handle == handle; });
                if (it != dyn->native_subs.end()) dyn->native_subs.erase(it);
            }
        }
        if (!committed) {
            if (dyn->on_unsub && !dyn->retired.load(std::memory_order_acquire)) {
                try {
                    dyn->on_unsub(dyn->host_ctx, dyn->generation, handle);
                } catch (...) {
                }
            }
            rec->destroy_user = nullptr;  // caller owns user data on failed subscribe
            return !owner_still_alive ? KILN_ERR_REVOKED : KILN_ERR_UNAVAILABLE;
        }

        if (out) *out = handle;
        if (impl_->env.notify_changed) impl_->env.notify_changed(impl_->env.ctx);
        return KILN_OK;
    }
    Impl::HotFunc& hf = impl_->hot_funcs[func_idx];
    Impl::ColdFunc& cf = impl_->cold_funcs[func_idx];

    if (!hf.side_ok) return KILN_GF_ERR_WRONG_SIDE;

    // A host projection always observes the catalog stability and priority
    // restrictions. This is independent of any field on the subscribing mod.
    // Mod subscriptions keep adv_mod for engine-boundary ordering and link aliases,
    // while stability is informational for mods (logged once on first use below).
    const bool adv_mod = catalog || ((desc->flags & KILN_GF_SUB_ADVANCED_MOD) != 0) || oa.advanced_mod;
    if (catalog && hf.stability != KILN_GF_STABILITY_ADVANCED) return KILN_GF_ERR_STABILITY_DENIED;

    if ((hf.modes & req_mode) == 0) return KILN_GF_ERR_MODE_DENIED;

    const std::string owner_label = impl_->name_of_owner(owner);
    const std::string sub_label = desc->label.len ? std::string(sv(desc->label)) : cf.id;

    std::shared_ptr<const EntryPlan> old_plan;
    KilnHandle handle = 0;
    {
        std::lock_guard ilock(impl_->install_mu);

        if (catalog && !observer_available(desc->func_id)) return KILN_ERR_UNAVAILABLE;
        if (!impl_->func_capability_enabled(func_idx)) return KILN_ERR_UNAVAILABLE;
        bool first_on_func = false;
        bool need_install = false;
        {
            std::lock_guard l(impl_->mu);
            first_on_func = !cf.hooked && cf.subs.empty();
            need_install = !cf.hooked && impl_->env.install_entry_hook != nullptr;
        }

        uintptr_t target = 0;
        if (first_on_func || need_install) {
            target = impl_->ensure_func_resolved(func_idx);
        }

        if (first_on_func && target != 0) {
            std::lock_guard l(impl_->mu);
            if (impl_->has_overlapping_hook_locked(target, func_idx, 0u, false)) return KILN_ERR_UNAVAILABLE;
        }

        if (need_install) {
            if (target == 0) return KILN_ERR_UNAVAILABLE;
            const bool checked = (desc->flags & KILN_GF_SUB_CHECKED) != 0;
            const uint32_t sret_size = cf.desc.sret ? cf.desc.ret_size : 0u;
            KilnHandle link_h = 0;
            const KilnResult hrc = impl_->env.install_entry_hook(
                impl_->env.ctx, func_idx, target, cf.desc.stack_args, sret_size, checked,
                &Impl::entry_trampoline, &hf, &link_h);
            if (hrc != KILN_OK) return hrc;
            if (catalog && link_h == 0) return KILN_ERR_UNAVAILABLE;
            cf.checked_entry.store(checked, std::memory_order_release);
            hf.hook_handle.store(link_h, std::memory_order_release);
            if (impl_->env.link_slot) {
                const uint32_t slot = impl_->env.link_slot(impl_->env.ctx, link_h);
                if (slot < kNoCallerSlot) {
                    hf.caller_slot.store(static_cast<uint16_t>(slot), std::memory_order_release);
                }
            }
            const size_t plen = impl_->installed_patch_len(target);
            std::lock_guard l(impl_->mu);
            cf.hooked = true;
            cf.patch_len = plen;
        }

        void* const account =
            impl_->env.subscriber_account
                ? impl_->env.subscriber_account(impl_->env.ctx, hf.hook_handle.load(std::memory_order_acquire),
                                                owner_label, cf.id)
                : nullptr;
        auto rec = std::make_shared<SubRecord>();
        rec->account = account;
        rec->owner = owner;
        rec->phase = desc->phase;
        rec->catalog = catalog;
        rec->needs_caller = (desc->flags & KILN_GF_SUB_NO_CALLER) == 0;
        rec->priority = desc->priority;
        // The engine boundary is reserved for Kiln: an advanced mod or an owner made through the public KilnApi
        // (owner_may_alias false) at kEngineBoundary ranks above Kiln's own there.
        rec->boundary = desc->priority == kEngineBoundary && !adv_mod &&
                        (owner == 0 || !impl_->env.owner_may_alias || impl_->env.owner_may_alias(impl_->env.ctx, owner));
        rec->owner_name = owner_label;
        rec->label = sub_label;
        rec->fn = fn;
        rec->user = user;

        std::lock_guard l(impl_->mu);
        if (!impl_->owner_is_alive(owner)) return KILN_ERR_REVOKED;
        handle = impl_->next_handle++;
        rec->handle = handle;
        rec->seq = impl_->next_seq++;
        cf.subs.push_back(rec);
        try {
            impl_->handles.emplace(handle, HandleEntry{HandleKind::Entry, func_idx, 0});
            Impl::publish_entry_plan(hf, cf, old_plan);
        } catch (...) {
            cf.subs.pop_back();
            impl_->handles.erase(handle);
            throw;
        }
        rec->destroy_user = desc->destroy_user;
        rec->on_disabled = on_disabled;
    }
    if (catalog) *out = handle;
    ebr::retire(std::move(old_plan));
    impl_->alias_link(hf.hook_handle.load(std::memory_order_acquire), owner);
    if (!catalog && adv_mod && hf.stability != KILN_GF_STABILITY_ADVANCED) {
        impl_->note_mod_use_slow(func_idx, owner, owner_label, false);
    }
    if (out) *out = handle;
    if (impl_->env.notify_changed) impl_->env.notify_changed(impl_->env.ctx);
    return KILN_OK;
}

KilnResult GameFunctionsCore::subscribe_tap(KilnOwner owner, const KilnGameFuncTapDesc* desc, KilnGameTapFn fn,
                                            void* user, KilnHandle* out) {
    if (!desc || desc->size < offsetof(KilnGameFuncTapDesc, on_disabled) || !fn || !str_valid(desc->label))
        return KILN_ERR_INVALID_ARGUMENT;
    const KilnGameFuncDisabledFn on_disabled =
        desc->size >= offsetof(KilnGameFuncTapDesc, on_disabled) + sizeof(desc->on_disabled) ? desc->on_disabled
                                                                                            : nullptr;
    if ((desc->flags & ~kKnownTapSubFlags) != 0) return KILN_ERR_INVALID_ARGUMENT;
    if (desc->mode != KILN_GF_TAP_OBSERVE && desc->mode != KILN_GF_TAP_MODIFY) return KILN_ERR_INVALID_ARGUMENT;

    const OwnerAccess oa = impl_->check_owner_access(owner);
    if (!oa.alive) return KILN_ERR_REVOKED;

    const uint32_t func_idx = impl_->find_func_idx(desc->func_id);
    if (func_idx == kNoIndex) return KILN_ERR_NOT_FOUND;
    Impl::HotFunc& hf = impl_->hot_funcs[func_idx];
    Impl::ColdFunc& cf = impl_->cold_funcs[func_idx];
    if (desc->tap_index >= cf.tap_count) return KILN_ERR_NOT_FOUND;
    const uint32_t flat = cf.tap_offset + desc->tap_index;
    Impl::HotTap& ht = impl_->hot_taps[flat];
    Impl::ColdTap& ct = impl_->cold_taps[flat];

    if (!hf.side_ok) return KILN_GF_ERR_WRONG_SIDE;

    const bool adv_mod = ((desc->flags & KILN_GF_SUB_ADVANCED_MOD) != 0) || oa.advanced_mod;

    if (desc->mode == KILN_GF_TAP_MODIFY && ct.desc.mode != KILN_GF_TAP_MODIFY) return KILN_GF_ERR_MODE_DENIED;

    // KILN_GF_SUB_TYPED_ISOLATED: ONLY honored for trusted Kiln owners (owner_may_alias && !adv_mod).
    // External mods and untrusted owners silently get the full 408B shadow copy + apply_reg_write_mask.
    uint32_t hot_flags = 0;
    if ((desc->flags & KILN_GF_SUB_TYPED_ISOLATED) != 0 && !adv_mod &&
        (!impl_->env.owner_may_alias || impl_->env.owner_may_alias(impl_->env.ctx, owner))) {
        hot_flags = kHotTapTypedIsolated;
    }

    const std::string owner_label = impl_->name_of_owner(owner);
    const std::string sub_label = desc->label.len ? std::string(sv(desc->label)) : (cf.id + "#" + ct.name);

    std::shared_ptr<const TapPlan> old_plan;
    KilnHandle handle = 0;
    {
        std::lock_guard ilock(impl_->install_mu);

        if (!impl_->tap_capability_enabled(flat)) return KILN_ERR_UNAVAILABLE;
        bool first_on_tap = false;
        bool need_install = false;
        {
            std::lock_guard l(impl_->mu);
            first_on_tap = !ct.hooked && ct.subs.empty();
            need_install = !ct.hooked && impl_->env.install_tap_hook != nullptr;
        }

        uintptr_t target = 0;
        if (first_on_tap || need_install) {
            target = impl_->ensure_tap_resolved(func_idx, desc->tap_index);
        }

        if (first_on_tap && target != 0) {
            std::lock_guard l(impl_->mu);
            if (impl_->has_overlapping_hook_locked(target, func_idx, desc->tap_index, true))
                return KILN_ERR_UNAVAILABLE;
        }

        if (need_install) {
            if (target == 0) return KILN_ERR_UNAVAILABLE;
            const bool checked = ct.desc.checked || ((desc->flags & KILN_GF_SUB_CHECKED) != 0);
            KilnHandle link_h = 0;
            const KilnResult hrc = impl_->env.install_tap_hook(
                impl_->env.ctx, func_idx, desc->tap_index, target, checked,
                &Impl::tap_trampoline, &ht, &link_h);
            if (hrc != KILN_OK) return hrc;
            ht.hook_handle.store(link_h, std::memory_order_release);
            if (impl_->env.link_slot) {
                const uint32_t slot = impl_->env.link_slot(impl_->env.ctx, link_h);
                if (slot < kNoCallerSlot) {
                    ht.caller_slot.store(static_cast<uint16_t>(slot), std::memory_order_release);
                }
            }
            const size_t plen = impl_->installed_patch_len(target);
            std::lock_guard l(impl_->mu);
            ct.hooked = true;
            ct.patch_len = plen;
        }

        void* const account =
            impl_->env.subscriber_account
                ? impl_->env.subscriber_account(impl_->env.ctx, ht.hook_handle.load(std::memory_order_acquire),
                                                owner_label, cf.id + "#" + ct.name)
                : nullptr;
        auto rec = std::make_shared<TapSubRecord>();
        rec->account = account;
        rec->owner = owner;
        rec->mode = desc->mode;
        rec->priority = desc->priority;
        rec->hot_flags = hot_flags;
        rec->needs_caller = (desc->flags & KILN_GF_SUB_NO_CALLER) == 0;
        rec->owner_name = owner_label;
        rec->label = sub_label;
        rec->fn = fn;
        rec->user = user;

        std::lock_guard l(impl_->mu);
        if (!impl_->owner_is_alive(owner)) return KILN_ERR_REVOKED;
        handle = impl_->next_handle++;
        rec->handle = handle;
        rec->seq = impl_->next_seq++;
        ct.subs.push_back(rec);
        try {
            impl_->handles.emplace(handle, HandleEntry{HandleKind::Tap, func_idx, desc->tap_index});
            Impl::publish_tap_plan(ht, ct, old_plan);
        } catch (...) {
            ct.subs.pop_back();
            impl_->handles.erase(handle);
            throw;
        }
        rec->destroy_user = desc->destroy_user;
        rec->on_disabled = on_disabled;
    }
    ebr::retire(std::move(old_plan));
    impl_->alias_link(ht.hook_handle.load(std::memory_order_acquire), owner);
    if (adv_mod && hf.stability != KILN_GF_STABILITY_ADVANCED) {
        impl_->note_mod_use_slow(func_idx, owner, owner_label, false);
    }
    if (out) *out = handle;
    if (impl_->env.notify_changed) impl_->env.notify_changed(impl_->env.ctx);
    return KILN_OK;
}

// A wrapper is a kiln.hooks raw link with a record here: nothing of it is in the entry plan, and no call pays for it.
// install_mu makes wraps one at a time and serialises them with first hooks (the overlap rule); no lock of the core is
// held while the link calls anything.
KilnResult GameFunctionsCore::wrap(KilnOwner owner, uint32_t stable_id, const KilnHookOrder* order, void* fn,
                                   void** original, KilnHandle* out) {
    if (out) *out = 0;
    if (!fn) return KILN_ERR_INVALID_ARGUMENT;
    KilnHookOrder ord{};
    if (order) {
        constexpr uint32_t kBase = offsetof(KilnHookOrder, flags);  // flags was appended in dev.21
        if (order->size < kBase || !str_valid(order->label) || !str_valid(order->before) || !str_valid(order->after))
            return KILN_ERR_INVALID_ARGUMENT;
        std::memcpy(&ord, order, std::min<size_t>(order->size, sizeof(ord)));
    }
    ord.size = sizeof(ord);

    const OwnerAccess oa = impl_->check_owner_access(owner);
    if (!oa.alive) return KILN_ERR_REVOKED;

    const uint32_t func_idx = impl_->find_func_idx(stable_id);
    if (func_idx == kNoIndex) {
        // A community function is a managed delegate: there is no game code of its own for a native link.
        if (impl_->dyn_count.load(std::memory_order_acquire) != 0) {
            std::lock_guard l(impl_->mu);
            if (impl_->dyn_by_stable.find(stable_id) != impl_->dyn_by_stable.end()) return KILN_GF_ERR_MODE_DENIED;
        }
        return KILN_ERR_NOT_FOUND;
    }
    Impl::HotFunc& hf = impl_->hot_funcs[func_idx];
    Impl::ColdFunc& cf = impl_->cold_funcs[func_idx];
    if (!hf.side_ok) return KILN_GF_ERR_WRONG_SIDE;
    // A wrapper does what a BEFORE, an AFTER and an OVERRIDE do. An entry that offers none of them (call-only, or only
    // taps: a place inside a function) takes no wrapper either.
    if ((hf.modes & (KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER | KILN_GF_MODE_OVERRIDE)) == 0)
        return KILN_GF_ERR_MODE_DENIED;
    if (!impl_->env.install_wrap || !impl_->env.remove_wrap) return KILN_ERR_UNAVAILABLE;

    Impl::Wrap rec;
    rec.owner = owner;
    rec.func_idx = func_idx;
    rec.fn = fn;
    rec.priority = ord.priority;
    rec.newest_first = (ord.flags & KILN_HOOK_NEWEST_FIRST) != 0;
    rec.owner_name = impl_->name_of_owner(owner);
    rec.label = ord.label.len ? std::string(sv(ord.label)) : cf.id;
    ord.label = KilnStr{rec.label.data(), rec.label.size()};
    const std::string owner_label = rec.owner_name;

    KilnHandle handle = 0;
    KilnHandle link = 0;
    {
        std::lock_guard ilock(impl_->install_mu);
        if (!impl_->func_capability_enabled(func_idx)) return KILN_ERR_UNAVAILABLE;
        const uintptr_t target = impl_->ensure_func_resolved(func_idx);
        if (target == 0) return KILN_ERR_UNAVAILABLE;
        rec.target = target;
        {
            // Everything that can fail is done before the link is placed.
            std::lock_guard l(impl_->mu);
            if (!cf.hooked && !cf.wrapped && cf.subs.empty() &&
                impl_->has_overlapping_hook_locked(target, func_idx, 0u, false))
                return KILN_ERR_UNAVAILABLE;
            impl_->wraps.reserve(impl_->wraps.size() + 1);
            handle = impl_->next_handle++;
            rec.handle = handle;
            impl_->handles.emplace(handle, HandleEntry{HandleKind::Wrap, func_idx, 0});
        }
        const auto forget = [&] {
            std::lock_guard l(impl_->mu);
            impl_->handles.erase(handle);
        };
        KilnResult rc = KILN_ERR_INTERNAL;
        try {
            // `original` goes to kiln.hooks as it is: it is written before `fn` can be reached.
            rc = impl_->env.install_wrap(impl_->env.ctx, owner, target, &ord, fn, original, &link);
        } catch (...) {
            forget();
            throw;
        }
        if (rc != KILN_OK || link == 0) {
            forget();
            return rc != KILN_OK ? rc : static_cast<KilnResult>(KILN_ERR_UNAVAILABLE);
        }
        rec.link = link;
        size_t patch_len = 0;
        try {
            patch_len = impl_->installed_patch_len(target);
        } catch (...) {  // the overlap rule then counts kMinPatchBytes
        }
        bool gone = false;
        {
            std::lock_guard l(impl_->mu);
            cf.wrapped = true;
            if (!cf.hooked) cf.patch_len = patch_len;
            // The same fn at this address again: kiln.hooks replaced that link, so its record goes with it.
            for (auto it = impl_->wraps.begin(); it != impl_->wraps.end();) {
                if (it->call_idx == kNoIndex && it->fn == fn && it->target == target) {
                    impl_->handles.erase(it->handle);
                    it = impl_->wraps.erase(it);
                } else {
                    ++it;
                }
            }
            // Asked under mu, which revoke_owner takes: an owner that ended meanwhile keeps no wrapper.
            if (!impl_->owner_is_alive(owner)) {
                impl_->handles.erase(handle);
                gone = true;
            } else {
                impl_->wraps.push_back(std::move(rec));  // reserved above
            }
        }
        if (gone) {
            (void)impl_->env.remove_wrap(impl_->env.ctx, link);
            return KILN_ERR_REVOKED;
        }
    }
    if (out) *out = handle;
    if (oa.advanced_mod && hf.stability != KILN_GF_STABILITY_ADVANCED) {
        impl_->note_mod_use_slow(func_idx, owner, owner_label, false);
    }
    if (impl_->env.notify_changed) impl_->env.notify_changed(impl_->env.ctx);
    return KILN_OK;
}

KilnResult GameFunctionsCore::wrap_call(KilnOwner owner, KilnStr name, const KilnHookOrder* order, void* fn,
                                        void** original, KilnHandle* out) {
    if (out) *out = 0;
    if (!fn || !str_valid(name) || !name.len) return KILN_ERR_INVALID_ARGUMENT;
    KilnHookOrder ord{};
    if (order) {
        constexpr uint32_t kBase = offsetof(KilnHookOrder, flags);
        if (order->size < kBase || !str_valid(order->label) || !str_valid(order->before) || !str_valid(order->after))
            return KILN_ERR_INVALID_ARGUMENT;
        std::memcpy(&ord, order, std::min<size_t>(order->size, sizeof(ord)));
    }
    ord.size = sizeof(ord);
    const std::string key(sv(name));
    if (key.find('#') == std::string::npos) return KILN_ERR_INVALID_ARGUMENT;

    const OwnerAccess oa = impl_->check_owner_access(owner);
    if (!oa.alive) return KILN_ERR_REVOKED;
    const auto found = impl_->call_by_name.find(key);
    if (found == impl_->call_by_name.end()) return KILN_ERR_NOT_FOUND;
    const uint32_t call_idx = found->second;
    const Impl::ColdCall& cc = impl_->calls[call_idx];
    if (!cc.side_ok) return KILN_GF_ERR_WRONG_SIDE;
    const uint32_t func_idx = cc.func_idx;

    Impl::Wrap rec;
    rec.owner = owner;
    rec.func_idx = func_idx;
    rec.call_idx = call_idx;
    rec.fn = fn;
    rec.priority = ord.priority;
    rec.newest_first = (ord.flags & KILN_HOOK_NEWEST_FIRST) != 0;
    rec.owner_name = impl_->name_of_owner(owner);
    rec.label = ord.label.len ? std::string(sv(ord.label)) : cc.name;
    ord.label = KilnStr{rec.label.data(), rec.label.size()};
    const std::string owner_label = rec.owner_name;

    KilnHandle handle = 0;
    KilnHandle link = 0;
    {
        std::lock_guard ilock(impl_->install_mu);
        uintptr_t site = 0, callee = 0;
        std::string why = impl_->call_places(call_idx, &site, &callee);
        if (!why.empty()) {
            if (impl_->note_refused(call_idx, owner, owner_label, why)) {
                if (impl_->env.log_call_refused) impl_->env.log_call_refused(impl_->env.ctx, cc.name, owner_label, why);
                if (impl_->env.notify_changed) impl_->env.notify_changed(impl_->env.ctx);
            }
            return KILN_ERR_UNAVAILABLE;
        }
        rec.target = site;
        {
            std::lock_guard l(impl_->mu);
            impl_->wraps.reserve(impl_->wraps.size() + 1);
            handle = impl_->next_handle++;
            rec.handle = handle;
            impl_->handles.emplace(handle, HandleEntry{HandleKind::Wrap, func_idx, 0});
        }
        const auto forget = [&] {
            std::lock_guard l(impl_->mu);
            impl_->handles.erase(handle);
        };
        KilnResult rc = KILN_ERR_INTERNAL;
        try {
            rc = impl_->env.install_call(impl_->env.ctx, owner, site, callee, &ord, fn, original, &link, &why);
        } catch (...) {
            forget();
            throw;
        }
        if (rc != KILN_OK || link == 0) {
            forget();
            if (!why.empty()) (void)impl_->note_refused(call_idx, owner, owner_label, why);  // kiln.hooks logged it
            if (impl_->env.notify_changed) impl_->env.notify_changed(impl_->env.ctx);
            return rc != KILN_OK ? rc : static_cast<KilnResult>(KILN_ERR_UNAVAILABLE);
        }
        rec.link = link;
        bool gone = false;
        {
            std::lock_guard l(impl_->mu);
            // The same fn on this call again: kiln.hooks replaced that link, so its record goes with it.
            for (auto it = impl_->wraps.begin(); it != impl_->wraps.end();) {
                if (it->call_idx == call_idx && it->fn == fn) {
                    impl_->handles.erase(it->handle);
                    it = impl_->wraps.erase(it);
                } else {
                    ++it;
                }
            }
            auto& refused = impl_->calls[call_idx].refused;  // it works now
            refused.erase(std::remove_if(refused.begin(), refused.end(),
                                         [&](const auto& r) { return r.mod == owner_label; }),
                          refused.end());
            // Asked under mu, which revoke_owner takes: an owner that ended meanwhile keeps no wrapper.
            if (!impl_->owner_is_alive(owner)) {
                impl_->handles.erase(handle);
                gone = true;
            } else {
                impl_->wraps.push_back(std::move(rec));  // reserved above
            }
        }
        if (gone) {
            (void)impl_->env.remove_wrap(impl_->env.ctx, link);
            return KILN_ERR_REVOKED;
        }
    }
    if (out) *out = handle;
    if (oa.advanced_mod && impl_->hot_funcs[func_idx].stability != KILN_GF_STABILITY_ADVANCED)
        impl_->note_mod_use_slow(func_idx, owner, owner_label, false);
    if (impl_->env.notify_changed) impl_->env.notify_changed(impl_->env.ctx);
    return KILN_OK;
}

KilnResult GameFunctionsCore::find_call(KilnStr name, KilnGameCallPointInfo* out) {
    if (!out || out->size < offsetof(KilnGameCallPointInfo, symbol) || !str_valid(name)) return KILN_ERR_INVALID_ARGUMENT;
    const auto found = impl_->call_by_name.find(std::string(sv(name)));
    if (found == impl_->call_by_name.end()) return KILN_ERR_NOT_FOUND;
    impl_->fill_call_info(found->second, out);
    return KILN_OK;
}

KilnResult GameFunctionsCore::call_at(uint32_t stable_id, uint32_t index, KilnGameCallPointInfo* out) {
    if (!out || out->size < offsetof(KilnGameCallPointInfo, symbol)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t idx = impl_->find_func_idx(stable_id);
    if (idx == kNoIndex || index >= impl_->cold_funcs[idx].call_count) return KILN_ERR_NOT_FOUND;
    impl_->fill_call_info(impl_->cold_funcs[idx].call_offset + index, out);
    return KILN_OK;
}

KilnResult GameFunctionsCore::call_link(KilnStr name, uint32_t index, KilnGameCallPointLink* out) {
    if (!out || out->size < sizeof(KilnGameCallPointLink) || !str_valid(name)) return KILN_ERR_INVALID_ARGUMENT;
    const auto found = impl_->call_by_name.find(std::string(sv(name)));
    if (found == impl_->call_by_name.end()) return KILN_ERR_NOT_FOUND;
    const std::vector<Impl::Wrap> rows = impl_->call_wraps(found->second);
    if (index >= rows.size()) return KILN_ERR_NOT_FOUND;
    const Impl::Wrap& w = rows[index];
    *out = KilnGameCallPointLink{};
    out->size = sizeof(KilnGameCallPointLink);
    out->priority = w.priority;
    out->newest_first = w.newest_first ? 1u : 0u;
    out->handle = w.handle;
    copy_field(out->owner, w.owner_name);
    copy_field(out->label, w.label);
    return KILN_OK;
}

KilnResult GameFunctionsCore::unsubscribe(KilnHandle h) {
    if (h == 0) return KILN_ERR_NOT_FOUND;

    std::shared_ptr<SubRecord> dropped_entry;
    std::shared_ptr<TapSubRecord> dropped_tap;
    std::shared_ptr<const EntryPlan> old_entry_plan;
    std::shared_ptr<const TapPlan> old_tap_plan;
    std::shared_ptr<DynamicEntry> dyn_owner;
    KilnHandle wrap_link = 0;
    {
        std::lock_guard l(impl_->mu);
        const auto hit = impl_->handles.find(h);
        if (hit == impl_->handles.end()) return KILN_ERR_NOT_FOUND;
        const HandleEntry he = hit->second;
        impl_->handles.erase(hit);

        if (he.kind == HandleKind::Wrap) {
            const auto it = std::find_if(impl_->wraps.begin(), impl_->wraps.end(),
                                         [h](const auto& w) { return w.handle == h; });
            if (it != impl_->wraps.end()) {
                wrap_link = it->link;
                impl_->wraps.erase(it);
            }
        } else if (he.kind == HandleKind::DynamicEntry) {
            const auto dit = impl_->dyn_by_stable.find(he.dyn_stable_id);
            if (dit != impl_->dyn_by_stable.end() && dit->second->generation == he.dyn_generation) {
                dyn_owner = dit->second;
                auto& subs = dyn_owner->native_subs;
                auto it = std::find_if(subs.begin(), subs.end(), [h](const auto& s) { return s->handle == h; });
                if (it != subs.end()) {
                    (*it)->active.store(false, std::memory_order_release);
                    dropped_entry = std::move(*it);
                    subs.erase(it);
                }
            }
        } else if (he.kind == HandleKind::Entry) {
            auto& hf = impl_->hot_funcs[he.func_idx];
            auto& cf = impl_->cold_funcs[he.func_idx];
            auto it = std::find_if(cf.subs.begin(), cf.subs.end(), [h](const auto& s) { return s->handle == h; });
            if (it != cf.subs.end()) {
                (*it)->active.store(false, std::memory_order_release);
                dropped_entry = std::move(*it);
                cf.subs.erase(it);
                Impl::publish_entry_plan(hf, cf, old_entry_plan, true);
            }
        } else {
            const uint32_t flat = impl_->cold_funcs[he.func_idx].tap_offset + he.tap_idx;
            auto& ht = impl_->hot_taps[flat];
            auto& ct = impl_->cold_taps[flat];
            auto it = std::find_if(ct.subs.begin(), ct.subs.end(), [h](const auto& s) { return s->handle == h; });
            if (it != ct.subs.end()) {
                (*it)->active.store(false, std::memory_order_release);
                dropped_tap = std::move(*it);
                ct.subs.erase(it);
                Impl::publish_tap_plan(ht, ct, old_tap_plan, true);
            }
        }
    }
    if (wrap_link) {
        // Nothing else to retire, and no reclaim here: this path waits for no call and runs nobody's destroy_user.
        // (kiln.hooks answers "not found" when the link is gone already.)
        (void)impl_->env.remove_wrap(impl_->env.ctx, wrap_link);
        if (impl_->env.notify_changed) impl_->env.notify_changed(impl_->env.ctx);
        return KILN_OK;
    }
    if (dyn_owner && dyn_owner->on_unsub && !dyn_owner->retired.load(std::memory_order_acquire)) {
        try {
            dyn_owner->on_unsub(dyn_owner->host_ctx, dyn_owner->generation, h);
        } catch (...) {
        }
    }
    dropped_entry.reset();
    dropped_tap.reset();
    dyn_owner.reset();
    ebr::retire(std::move(old_entry_plan));
    ebr::retire(std::move(old_tap_plan));
    ebr::reclaim();
    if (impl_->env.notify_changed) impl_->env.notify_changed(impl_->env.ctx);
    return KILN_OK;
}

uint32_t GameFunctionsCore::revoke_owner(KilnOwner owner) {
    if (owner == 0) return 0;

    std::vector<std::shared_ptr<SubRecord>> dropped_entries;
    std::vector<std::shared_ptr<TapSubRecord>> dropped_taps;
    std::vector<std::shared_ptr<const EntryPlan>> old_entry_plans;
    std::vector<std::shared_ptr<const TapPlan>> old_tap_plans;
    std::vector<std::pair<std::shared_ptr<DynamicEntry>, KilnHandle>> dyn_unsubs;
    std::vector<std::shared_ptr<DynamicEntry>> retired_providers;
    uint32_t removed = 0;
    bool dyn_changed = false, refusals_changed = false;
    old_entry_plans.reserve(impl_->num_funcs);
    old_tap_plans.reserve(impl_->num_taps);

    // The wrappers first, so they are out before any of this owner's destroy_user runs. One at a time, outside mu: no
    // allocation, no wait.
    for (;;) {
        KilnHandle link = 0;
        {
            std::lock_guard l(impl_->mu);
            const auto it = std::find_if(impl_->wraps.begin(), impl_->wraps.end(),
                                         [owner](const auto& w) { return w.owner == owner; });
            if (it == impl_->wraps.end()) break;
            link = it->link;
            impl_->handles.erase(it->handle);
            impl_->wraps.erase(it);
        }
        (void)impl_->env.remove_wrap(impl_->env.ctx, link);
        ++removed;
    }

    {
        std::lock_guard l(impl_->mu);
        impl_->use_log.retire(owner);
        for (Impl::ColdCall& cc : impl_->calls) {  // what was refused to a mod that is gone is no conflict any more
            const auto gone = std::remove_if(cc.refused.begin(), cc.refused.end(),
                                             [owner](const auto& r) { return r.owner == owner; });
            refusals_changed |= gone != cc.refused.end();
            cc.refused.erase(gone, cc.refused.end());
        }
        for (uint32_t fi = 0; fi < impl_->num_funcs; ++fi) {
            auto& hf = impl_->hot_funcs[fi];
            auto& cf = impl_->cold_funcs[fi];
            bool fn_changed = false;
            for (auto it = cf.subs.begin(); it != cf.subs.end();) {
                if ((*it)->owner == owner) {
                    (*it)->active.store(false, std::memory_order_release);
                    impl_->handles.erase((*it)->handle);
                    dropped_entries.push_back(std::move(*it));
                    it = cf.subs.erase(it);
                    fn_changed = true;
                    ++removed;
                } else {
                    ++it;
                }
            }
            if (fn_changed) {
                std::shared_ptr<const EntryPlan> old;
                Impl::publish_entry_plan(hf, cf, old, true);
                old_entry_plans.push_back(std::move(old));
            }
            for (uint32_t ti = 0; ti < cf.tap_count; ++ti) {
                const uint32_t flat = cf.tap_offset + ti;
                auto& ht = impl_->hot_taps[flat];
                auto& ct = impl_->cold_taps[flat];
                bool tap_changed = false;
                for (auto it = ct.subs.begin(); it != ct.subs.end();) {
                    if ((*it)->owner == owner) {
                        (*it)->active.store(false, std::memory_order_release);
                        impl_->handles.erase((*it)->handle);
                        dropped_taps.push_back(std::move(*it));
                        it = ct.subs.erase(it);
                        tap_changed = true;
                        ++removed;
                    } else {
                        ++it;
                    }
                }
                if (tap_changed) {
                    std::shared_ptr<const TapPlan> old;
                    Impl::publish_tap_plan(ht, ct, old, true);
                    old_tap_plans.push_back(std::move(old));
                }
            }
        }

        // Sweep dynamic entries: retire entries owned by `owner`, and revoke `owner`'s native subscriptions elsewhere.
        for (auto it = impl_->dyn_list.begin(); it != impl_->dyn_list.end();) {
            auto& dyn = *it;
            if (dyn->provider_owner == owner) {
                dyn->frozen.store(true, std::memory_order_release);
                dyn->retired.store(true, std::memory_order_release);
                dyn->state_fast.store(KILN_GF_STATE_UNAVAILABLE, std::memory_order_release);
                dyn->summary_state = KILN_GF_STATE_UNAVAILABLE;
                dyn->conflict_count = 0;
                impl_->dyn_by_stable.erase(dyn->stable_id);
                impl_->dyn_by_id.erase(dyn->id);
                for (auto& s : dyn->native_subs) {
                    s->active.store(false, std::memory_order_release);
                    impl_->handles.erase(s->handle);
                    dropped_entries.push_back(std::move(s));
                    ++removed;
                }
                dyn->native_subs.clear();
                retired_providers.push_back(std::move(dyn));
                it = impl_->dyn_list.erase(it);
                dyn_changed = true;
            } else {
                for (auto sit = dyn->native_subs.begin(); sit != dyn->native_subs.end();) {
                    if ((*sit)->owner == owner) {
                        (*sit)->active.store(false, std::memory_order_release);
                        const KilnHandle sh = (*sit)->handle;
                        impl_->handles.erase(sh);
                        dyn_unsubs.emplace_back(dyn, sh);
                        dropped_entries.push_back(std::move(*sit));
                        sit = dyn->native_subs.erase(sit);
                        ++removed;
                    } else {
                        ++sit;
                    }
                }
                ++it;
            }
        }
        if (dyn_changed) {
            impl_->dyn_count.store(static_cast<uint32_t>(impl_->dyn_list.size()), std::memory_order_release);
        }
    }

    for (auto& [dyn, sh] : dyn_unsubs) {
        if (dyn->on_unsub && !dyn->retired.load(std::memory_order_acquire)) {
            try {
                dyn->on_unsub(dyn->host_ctx, dyn->generation, sh);
            } catch (...) {
            }
        }
    }
    dyn_unsubs.clear();
    dropped_entries.clear();
    dropped_taps.clear();
    retired_providers.clear();
    for (auto& p : old_entry_plans) ebr::retire(std::move(p));
    for (auto& p : old_tap_plans) ebr::retire(std::move(p));
    ebr::reclaim();
    if ((removed > 0 || dyn_changed || refusals_changed) && impl_->env.notify_changed)
        impl_->env.notify_changed(impl_->env.ctx);
    return removed;
}

uint32_t GameFunctionsCore::suspend_owner(KilnOwner owner) {
    if (owner == 0) return 0;
    std::vector<std::shared_ptr<const EntryPlan>> old_entry_plans;
    std::vector<std::shared_ptr<const TapPlan>> old_tap_plans;
    uint32_t paused = 0;
    {
        std::lock_guard l(impl_->mu);
        // Dynamic providers keep their own handle list. Leave it in place for rollback,
        // but close dispatch through invoke_dynamic_sub under the same lock as its lookup.
        for (const auto& dyn : impl_->dyn_list) {
            for (const auto& s : dyn->native_subs) {
                if (s->owner == owner && s->active.exchange(false, std::memory_order_acq_rel)) {
                    s->suspended = true;
                    ++paused;
                }
            }
        }
        for (uint32_t fi = 0; fi < impl_->num_funcs; ++fi) {
            auto& hf = impl_->hot_funcs[fi];
            auto& cf = impl_->cold_funcs[fi];
            bool fn_changed = false;
            for (const auto& s : cf.subs) {
                if (s->owner == owner && s->active.load(std::memory_order_acquire)) {
                    s->suspended = true;
                    s->active.store(false, std::memory_order_release);
                    fn_changed = true;
                    ++paused;
                }
            }
            if (fn_changed) {
                std::shared_ptr<const EntryPlan> old;
                Impl::publish_entry_plan(hf, cf, old, true);
                old_entry_plans.push_back(std::move(old));
            }
            for (uint32_t ti = 0; ti < cf.tap_count; ++ti) {
                const uint32_t flat = cf.tap_offset + ti;
                auto& ht = impl_->hot_taps[flat];
                auto& ct = impl_->cold_taps[flat];
                bool tap_changed = false;
                for (const auto& s : ct.subs) {
                    if (s->owner == owner && s->active.load(std::memory_order_acquire)) {
                        s->suspended = true;
                        s->active.store(false, std::memory_order_release);
                        tap_changed = true;
                        ++paused;
                    }
                }
                if (tap_changed) {
                    std::shared_ptr<const TapPlan> old;
                    Impl::publish_tap_plan(ht, ct, old, true);
                    old_tap_plans.push_back(std::move(old));
                }
            }
        }
    }
    for (auto& p : old_entry_plans) ebr::retire(std::move(p));
    for (auto& p : old_tap_plans) ebr::retire(std::move(p));
    ebr::reclaim();
    if (paused > 0 && impl_->env.notify_changed) impl_->env.notify_changed(impl_->env.ctx);
    return paused;
}

uint32_t GameFunctionsCore::resume_owner(KilnOwner owner) {
    if (owner == 0) return 0;
    std::vector<std::shared_ptr<const EntryPlan>> old_entry_plans;
    std::vector<std::shared_ptr<const TapPlan>> old_tap_plans;
    uint32_t restored = 0;
    {
        std::lock_guard l(impl_->mu);
        for (const auto& dyn : impl_->dyn_list) {
            for (const auto& s : dyn->native_subs) {
                if (s->owner == owner && s->suspended) {
                    s->suspended = false;
                    s->active.store(true, std::memory_order_release);
                    ++restored;
                }
            }
        }
        for (uint32_t fi = 0; fi < impl_->num_funcs; ++fi) {
            auto& hf = impl_->hot_funcs[fi];
            auto& cf = impl_->cold_funcs[fi];
            bool fn_changed = false;
            for (const auto& s : cf.subs) {
                if (s->owner == owner && s->suspended) {
                    s->suspended = false;
                    s->active.store(true, std::memory_order_release);
                    fn_changed = true;
                    ++restored;
                }
            }
            if (fn_changed) {
                std::shared_ptr<const EntryPlan> old;
                Impl::publish_entry_plan(hf, cf, old, false);
                old_entry_plans.push_back(std::move(old));
            }
            for (uint32_t ti = 0; ti < cf.tap_count; ++ti) {
                const uint32_t flat = cf.tap_offset + ti;
                auto& ht = impl_->hot_taps[flat];
                auto& ct = impl_->cold_taps[flat];
                bool tap_changed = false;
                for (const auto& s : ct.subs) {
                    if (s->owner == owner && s->suspended) {
                        s->suspended = false;
                        s->active.store(true, std::memory_order_release);
                        tap_changed = true;
                        ++restored;
                    }
                }
                if (tap_changed) {
                    std::shared_ptr<const TapPlan> old;
                    Impl::publish_tap_plan(ht, ct, old, false);
                    old_tap_plans.push_back(std::move(old));
                }
            }
        }
    }
    for (auto& p : old_entry_plans) ebr::retire(std::move(p));
    for (auto& p : old_tap_plans) ebr::retire(std::move(p));
    ebr::reclaim();
    if (restored > 0 && impl_->env.notify_changed) impl_->env.notify_changed(impl_->env.ctx);
    return restored;
}

// ---- Private Managed-Host Dynamic Community Functions ---------------------------------------------------------------

uint32_t GameFunctionsCore::derive_dynamic_stable_id(std::string_view id) noexcept {
    return derive_dynamic_stable_id_impl(id);
}

uint32_t GameFunctionsCore::derive_dynamic_id(std::string_view id) const noexcept {
    if (impl_->env.derive_dynamic_id_for_test) {
        try {
            return impl_->env.derive_dynamic_id_for_test(impl_->env.ctx, id);
        } catch (...) {
            return 0u;
        }
    }
    return derive_dynamic_stable_id_impl(id);
}

KilnResult GameFunctionsCore::publish_dynamic(const dynamic_host::KilnDynamicGameFuncDesc* desc,
                                              dynamic_host::KilnDynamicPublishOut* out) {
    if (!desc || desc->size != sizeof(dynamic_host::KilnDynamicGameFuncDesc) || !out ||
        out->size != sizeof(dynamic_host::KilnDynamicPublishOut)) {
        return KILN_ERR_INVALID_ARGUMENT;
    }
    if (!desc->host_ctx || !desc->call_fn || !desc->release_fn) return KILN_ERR_INVALID_ARGUMENT;
    if ((desc->flags & ~kKnownDynFlags) != 0) return KILN_ERR_INVALID_ARGUMENT;
    if (desc->side != KILN_GF_SIDE_SERVER && desc->side != KILN_GF_SIDE_CLIENT && desc->side != KILN_GF_SIDE_BOTH)
        return KILN_ERR_INVALID_ARGUMENT;
    if (desc->thread != KILN_GF_THREAD_ANY && desc->thread != KILN_GF_THREAD_SERVER_TICK &&
        desc->thread != KILN_GF_THREAD_CLIENT_MAIN) {
        return KILN_ERR_INVALID_ARGUMENT;
    }
    if (desc->modes == 0u || (desc->modes & ~kAllEntryModes) != 0u) return KILN_ERR_INVALID_ARGUMENT;
    if ((desc->modes & KILN_GF_MODE_CANCEL) != 0u && (desc->modes & KILN_GF_MODE_BEFORE) == 0u)
        return KILN_ERR_INVALID_ARGUMENT;
    if (desc->state != KILN_GF_STATE_RESOLVED && desc->state != KILN_GF_STATE_HOOKED &&
        desc->state != KILN_GF_STATE_FAULTED && desc->state != KILN_GF_STATE_UNAVAILABLE) {
        return KILN_ERR_INVALID_ARGUMENT;
    }

    const bool native_callable = (desc->flags & KILN_GF_DYN_NATIVE_CALLABLE) != 0;
    if (native_callable) {
        if (!desc->on_sub || !desc->on_unsub) return KILN_ERR_INVALID_ARGUMENT;
        if (desc->arg_count < 1u || desc->arg_count > 7u) return KILN_ERR_INVALID_ARGUMENT;
        const uint32_t expected_stack = desc->arg_count > 4u ? (desc->arg_count - 4u) : 0u;
        if (desc->stack_args != expected_stack) return KILN_ERR_INVALID_ARGUMENT;
    } else {
        if (desc->on_sub && !desc->on_unsub) return KILN_ERR_INVALID_ARGUMENT;
        if (desc->arg_count > 7u || desc->stack_args > 3u) return KILN_ERR_INVALID_ARGUMENT;
    }

    if (!str_valid(desc->id) || !str_valid(desc->owner_id) || !str_valid(desc->display_name) ||
        !str_valid(desc->version)) {
        return KILN_ERR_INVALID_ARGUMENT;
    }
    const std::string_view id_sv = sv(desc->id);
    const std::string_view owner_sv = sv(desc->owner_id);
    const std::string_view dn_sv = sv(desc->display_name);
    const std::string_view ver_sv = sv(desc->version);
    if (!valid_dynamic_canonical_id(id_sv, owner_sv)) return KILN_ERR_INVALID_ARGUMENT;
    if (dn_sv.size() > kMaxDynamicDisplayLen || ver_sv.size() > kMaxDynamicVersionLen)
        return KILN_ERR_INVALID_ARGUMENT;

    // Provider owner must be alive, created by the managed host, and match "mod:<owner_id>".
    if (desc->provider_owner == 0) return KILN_ERR_INVALID_ARGUMENT;
    if (!impl_->env.owner_is_managed_host || !impl_->env.owner_is_managed_host(impl_->env.ctx, desc->provider_owner))
        return KILN_ERR_INVALID_ARGUMENT;
    if (!impl_->owner_is_alive(desc->provider_owner)) return KILN_ERR_REVOKED;
    const std::string expected_owner_name = std::string("mod:") + std::string(owner_sv);
    if (impl_->name_of_owner(desc->provider_owner) != expected_owner_name) return KILN_ERR_INVALID_ARGUMENT;

    const std::string id_str(id_sv);
    // Built-in catalog IDs are reserved and always take precedence.
    if (impl_->by_id.find(id_str) != impl_->by_id.end()) return KILN_ERR_INVALID_ARGUMENT;

    const uint32_t sid = derive_dynamic_id(id_sv);
    if (sid < KILN_GF_DYNAMIC_ID_MIN || sid > KILN_GF_DYNAMIC_ID_MAX) return KILN_ERR_INVALID_ARGUMENT;
    if (impl_->find_func_idx(sid) != kNoIndex) return KILN_ERR_INVALID_ARGUMENT;

    auto entry = std::make_shared<DynamicEntry>();
    entry->stable_id = sid;
    entry->provider_owner = desc->provider_owner;
    entry->id = id_str;
    entry->owner_id = std::string(owner_sv);
    entry->display_name = dn_sv.empty() ? default_dynamic_display_name(id_sv) : std::string(dn_sv);
    entry->version = std::string(ver_sv);
    entry->side = desc->side;
    entry->thread = desc->thread;
    entry->modes = desc->modes;
    entry->dyn_flags = desc->flags;
    entry->arg_count = desc->arg_count;
    entry->stack_args = desc->stack_args;
    entry->side_ok = side_matches(impl_->env.side, desc->side);
    entry->summary_state = desc->state;
    entry->state_fast.store(entry->side_ok ? desc->state : KILN_GF_STATE_UNAVAILABLE, std::memory_order_relaxed);

    uint64_t gen = 0;
    {
        std::lock_guard l(impl_->mu);
        if (impl_->dyn_by_id.find(id_str) != impl_->dyn_by_id.end()) return KILN_ERR_INVALID_ARGUMENT;
        if (impl_->dyn_by_stable.find(sid) != impl_->dyn_by_stable.end()) return KILN_ERR_INVALID_ARGUMENT;
        const auto hist = impl_->dyn_id_history.find(sid);
        if (hist != impl_->dyn_id_history.end() && hist->second != id_str) {
            return KILN_ERR_INVALID_ARGUMENT;  // Retained collision check across retirement.
        }
        gen = impl_->next_dyn_gen++;
        entry->generation = gen;
        // Commit callbacks only once admitted so failed publishes never invoke release_fn.
        entry->host_ctx = desc->host_ctx;
        entry->call_fn = desc->call_fn;
        entry->on_sub = desc->on_sub;
        entry->on_unsub = desc->on_unsub;
        entry->release_fn = desc->release_fn;

        impl_->dyn_id_history.emplace(sid, id_str);
        impl_->dyn_by_stable.emplace(sid, entry);
        impl_->dyn_by_id.emplace(id_str, entry);
        auto pos = std::lower_bound(impl_->dyn_list.begin(), impl_->dyn_list.end(), id_str,
                                    [](const auto& a, const std::string& b) { return a->id < b; });
        impl_->dyn_list.insert(pos, entry);
        impl_->dyn_count.store(static_cast<uint32_t>(impl_->dyn_list.size()), std::memory_order_release);
    }

    out->size = sizeof(dynamic_host::KilnDynamicPublishOut);
    out->stable_id = sid;
    out->generation = gen;
    if (impl_->env.notify_changed) impl_->env.notify_changed(impl_->env.ctx);
    return KILN_OK;
}

KilnResult GameFunctionsCore::sync_dynamic(uint32_t stable_id, uint64_t generation,
                                           const dynamic_host::KilnDynamicSyncDesc* sync) {
    if (!sync || sync->size != sizeof(dynamic_host::KilnDynamicSyncDesc) || generation == 0)
        return KILN_ERR_INVALID_ARGUMENT;
    if (sync->state != KILN_GF_STATE_RESOLVED && sync->state != KILN_GF_STATE_HOOKED &&
        sync->state != KILN_GF_STATE_FAULTED && sync->state != KILN_GF_STATE_UNAVAILABLE) {
        return KILN_ERR_INVALID_ARGUMENT;
    }
    if ((sync->sub_summary_count > 0 && !sync->sub_summaries) ||
        (sync->override_summary_count > 0 && !sync->override_summaries)) {
        return KILN_ERR_INVALID_ARGUMENT;
    }

    const size_t sub_n = std::min<size_t>(sync->sub_summary_count, kMaxDynamicSubSummaries);
    const size_t ov_n = std::min<size_t>(sync->override_summary_count, kMaxDynamicSubSummaries);
    std::vector<DynamicSubSummaryCopy> subs;
    std::vector<DynamicSubSummaryCopy> ovs;
    subs.reserve(sub_n);
    ovs.reserve(ov_n);
    for (size_t i = 0; i < sub_n; ++i) {
        const auto& s = sync->sub_summaries[i];
        if (!str_valid(s.owner) || !str_valid(s.label)) return KILN_ERR_INVALID_ARGUMENT;
        subs.push_back(DynamicSubSummaryCopy{s.phase, s.priority, std::string(sv(s.owner)), std::string(sv(s.label))});
    }
    for (size_t i = 0; i < ov_n; ++i) {
        const auto& o = sync->override_summaries[i];
        if (!str_valid(o.owner) || !str_valid(o.label)) return KILN_ERR_INVALID_ARGUMENT;
        ovs.push_back(DynamicSubSummaryCopy{o.phase, o.priority, std::string(sv(o.owner)), std::string(sv(o.label))});
    }

    bool changed = false;
    {
        std::lock_guard l(impl_->mu);
        const auto it = impl_->dyn_by_stable.find(stable_id);
        if (it == impl_->dyn_by_stable.end() || it->second->generation != generation) return KILN_ERR_NOT_FOUND;
        auto& e = *it->second;
        if (e.retired.load(std::memory_order_acquire)) return KILN_ERR_NOT_FOUND;
        const uint32_t next_state = e.frozen.load(std::memory_order_acquire) ? KILN_GF_STATE_UNAVAILABLE : sync->state;
        const bool avail =
            e.side_ok && (next_state == KILN_GF_STATE_RESOLVED || next_state == KILN_GF_STATE_HOOKED);
        e.summary_state = next_state;
        e.subscriber_count = sync->subscriber_count;
        e.override_count = sync->override_count;
        e.conflict_count = (avail && sync->override_count >= 2u) ? 1u : 0u;
        e.subscribers = std::move(subs);
        e.overrides = std::move(ovs);
        e.state_fast.store(e.side_ok ? next_state : KILN_GF_STATE_UNAVAILABLE, std::memory_order_release);
        changed = true;
    }
    if (changed && impl_->env.notify_changed) impl_->env.notify_changed(impl_->env.ctx);
    return KILN_OK;
}

void GameFunctionsCore::record_dynamic_call(uint32_t stable_id, uint64_t generation, bool faulted) noexcept {
    if (generation == 0 || impl_->dyn_count.load(std::memory_order_acquire) == 0) return;
    std::shared_ptr<DynamicEntry> entry;
    {
        std::lock_guard l(impl_->mu);
        const auto it = impl_->dyn_by_stable.find(stable_id);
        if (it == impl_->dyn_by_stable.end() || it->second->generation != generation) return;
        entry = it->second;
    }
    entry->call_count.fetch_add(1, std::memory_order_relaxed);
    if (faulted) entry->fault_count.fetch_add(1, std::memory_order_relaxed);
}

KilnResult GameFunctionsCore::freeze_dynamic(uint32_t stable_id, uint64_t generation, uint32_t state) {
    if (generation == 0) return KILN_ERR_INVALID_ARGUMENT;
    if (state != KILN_GF_STATE_FAULTED && state != KILN_GF_STATE_UNAVAILABLE) return KILN_ERR_INVALID_ARGUMENT;
    {
        std::lock_guard l(impl_->mu);
        const auto it = impl_->dyn_by_stable.find(stable_id);
        if (it == impl_->dyn_by_stable.end() || it->second->generation != generation) return KILN_ERR_NOT_FOUND;
        auto& e = *it->second;
        e.frozen.store(true, std::memory_order_release);
        e.summary_state = state;
        e.conflict_count = 0;
        e.state_fast.store(state, std::memory_order_release);
    }
    if (impl_->env.notify_changed) impl_->env.notify_changed(impl_->env.ctx);
    return KILN_OK;
}

KilnResult GameFunctionsCore::retire_dynamic(uint32_t stable_id, uint64_t generation) {
    if (generation == 0) return KILN_ERR_INVALID_ARGUMENT;
    std::shared_ptr<DynamicEntry> retired;
    std::vector<std::shared_ptr<SubRecord>> dropped_subs;
    {
        std::lock_guard l(impl_->mu);
        const auto it = impl_->dyn_by_stable.find(stable_id);
        if (it == impl_->dyn_by_stable.end() || it->second->generation != generation) return KILN_ERR_NOT_FOUND;
        retired = std::move(it->second);
        impl_->dyn_by_stable.erase(it);
        impl_->dyn_by_id.erase(retired->id);
        auto lit = std::find_if(impl_->dyn_list.begin(), impl_->dyn_list.end(),
                                [&](const auto& e) { return e.get() == retired.get(); });
        if (lit != impl_->dyn_list.end()) impl_->dyn_list.erase(lit);
        impl_->dyn_count.store(static_cast<uint32_t>(impl_->dyn_list.size()), std::memory_order_release);

        retired->frozen.store(true, std::memory_order_release);
        retired->retired.store(true, std::memory_order_release);
        retired->state_fast.store(KILN_GF_STATE_UNAVAILABLE, std::memory_order_release);
        retired->summary_state = KILN_GF_STATE_UNAVAILABLE;
        retired->conflict_count = 0;

        for (auto& s : retired->native_subs) {
            s->active.store(false, std::memory_order_release);
            impl_->handles.erase(s->handle);
            dropped_subs.push_back(std::move(s));
        }
        retired->native_subs.clear();
    }
    // Drop native subscriber records and retired DynamicEntry outside mu. If no calls are in flight,
    // ~DynamicEntry() fires release_fn(host_ctx) immediately; otherwise it fires when the last in-flight
    // call releases its pinned shared_ptr<DynamicEntry>.
    dropped_subs.clear();
    retired.reset();
    if (impl_->env.notify_changed) impl_->env.notify_changed(impl_->env.ctx);
    return KILN_OK;
}

KilnResult GameFunctionsCore::invoke_dynamic_sub(uint32_t stable_id, uint64_t generation, KilnHandle sub_handle,
                                                 KilnGameFuncCall* call, dynamic_host::DynamicOrigFn orig_fn,
                                                 void* orig_ctx, dynamic_host::KilnDynamicInvokeOut* out) {
    if (!call || call->size < sizeof(KilnGameFuncCall) || !call->frame || !out ||
        out->size < sizeof(dynamic_host::KilnDynamicInvokeOut) || generation == 0 || sub_handle == 0) {
        return KILN_ERR_INVALID_ARGUMENT;
    }
    out->size = sizeof(dynamic_host::KilnDynamicInvokeOut);
    out->orig_called = 0;
    out->orig_rc = KILN_OK;
    out->faulted = 0;

    std::shared_ptr<DynamicEntry> entry;
    std::shared_ptr<SubRecord> sub;
    {
        std::lock_guard l(impl_->mu);
        const auto dit = impl_->dyn_by_stable.find(stable_id);
        if (dit == impl_->dyn_by_stable.end() || dit->second->generation != generation) return KILN_ERR_NOT_FOUND;
        entry = dit->second;
        if (entry->retired.load(std::memory_order_acquire)) return KILN_ERR_NOT_FOUND;
        auto sit = std::find_if(entry->native_subs.begin(), entry->native_subs.end(),
                                [sub_handle](const auto& s) { return s->handle == sub_handle; });
        if (sit == entry->native_subs.end() || !(*sit)->active.load(std::memory_order_acquire))
            return KILN_ERR_NOT_FOUND;
        sub = *sit;
    }

    // Check subscriber owner is still alive outside mu.
    if (!impl_->owner_is_alive(sub->owner)) return KILN_ERR_REVOKED;

    call->func_id = entry->stable_id;
    call->handle = sub->handle;
    call->reserved = nullptr;

    OrigContext orig_ctx_obj{};
    bool ok = false;
    if (orig_fn != nullptr) {
        orig_ctx_obj.core = this;
        orig_ctx_obj.expected_call = call;
        orig_ctx_obj.frame = call->frame;
        orig_ctx_obj.orig_mode = OrigMode::DynamicHost;
        orig_ctx_obj.dyn_orig_fn = orig_fn;
        orig_ctx_obj.dyn_orig_ctx = orig_ctx;
        OrigScope scope(orig_ctx_obj);
        call->reserved = &orig_ctx_obj;
        if (impl_->env.guarded_invoke_sub) {
            ok = impl_->env.guarded_invoke_sub(impl_->env.ctx, sub->fn, call, sub->user, &orig_ctx_obj.in_original);
        } else {
            try {
                sub->fn(call, sub->user);
                ok = true;
            } catch (...) {
                ok = false;
            }
        }
        call->reserved = nullptr;
        out->orig_called = orig_ctx_obj.called ? 1u : 0u;
        out->orig_rc = orig_ctx_obj.orig_rc;
    } else {
        if (impl_->env.guarded_invoke_sub) {
            ok = impl_->env.guarded_invoke_sub(impl_->env.ctx, sub->fn, call, sub->user, nullptr);
        } else {
            try {
                sub->fn(call, sub->user);
                ok = true;
            } catch (...) {
                ok = false;
            }
        }
    }

    if (!ok) {
        out->faulted = 1u;
        impl_->disable_dynamic_faulted(entry, sub->owner, sub->handle, phase_name_of(sub->phase));
    }
    return KILN_OK;
}

KilnResult GameFunctionsCore::disable_dynamic_sub(uint32_t stable_id, uint64_t generation, KilnHandle sub_handle,
                                                  uint32_t phase) {
    if (generation == 0 || sub_handle == 0) return KILN_ERR_INVALID_ARGUMENT;
    std::shared_ptr<DynamicEntry> entry;
    KilnOwner sub_owner = 0;
    {
        std::lock_guard l(impl_->mu);
        const auto dit = impl_->dyn_by_stable.find(stable_id);
        if (dit == impl_->dyn_by_stable.end() || dit->second->generation != generation) return KILN_ERR_NOT_FOUND;
        entry = dit->second;
        auto sit = std::find_if(entry->native_subs.begin(), entry->native_subs.end(),
                                [sub_handle](const auto& s) { return s->handle == sub_handle; });
        if (sit == entry->native_subs.end()) return KILN_ERR_NOT_FOUND;
        sub_owner = (*sit)->owner;
    }
    impl_->disable_dynamic_faulted(entry, sub_owner, sub_handle, phase_name_of(phase));
    return KILN_OK;
}

KilnResult GameFunctionsCore::read_entry_text(uint32_t stable_id, uint32_t field, char* buf, size_t cap,
                                              size_t* out_len) {
    if (!buf && cap > 0) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t idx = impl_->find_func_idx(stable_id);
    if (idx != kNoIndex) {
        const auto& cf = impl_->cold_funcs[idx];
        switch (field) {
            case KILN_GF_TEXT_ID: return copy_out(cf.id, buf, cap, out_len);
            case KILN_GF_TEXT_DISPLAY_NAME: return copy_out(cf.display_name, buf, cap, out_len);
            case KILN_GF_TEXT_OWNER: return copy_out(std::string(), buf, cap, out_len);
            case KILN_GF_TEXT_VERSION: return copy_out(std::string(), buf, cap, out_len);
            default: return KILN_ERR_INVALID_ARGUMENT;
        }
    }
    std::shared_ptr<DynamicEntry> dyn;
    {
        std::lock_guard l(impl_->mu);
        const auto dit = impl_->dyn_by_stable.find(stable_id);
        if (dit == impl_->dyn_by_stable.end()) return KILN_ERR_NOT_FOUND;
        dyn = dit->second;
    }
    switch (field) {
        case KILN_GF_TEXT_ID: return copy_out(dyn->id, buf, cap, out_len);
        case KILN_GF_TEXT_DISPLAY_NAME: return copy_out(dyn->display_name, buf, cap, out_len);
        case KILN_GF_TEXT_OWNER: return copy_out(dyn->owner_id, buf, cap, out_len);
        case KILN_GF_TEXT_VERSION: return copy_out(dyn->version, buf, cap, out_len);
        default: return KILN_ERR_INVALID_ARGUMENT;
    }
}

// ---- Direct Call, Prepare Call & Original Invocation ----------------------------------------------------------------

KilnResult GameFunctionsCore::call(KilnOwner owner, uint32_t stable_id, KilnCallFrame* frame) {
    if (!frame) return KILN_ERR_INVALID_ARGUMENT;
    const OwnerAccess oa = impl_->check_owner_access(owner);
    if (!oa.alive) return KILN_ERR_REVOKED;

    const uint32_t func_idx = impl_->find_func_idx(stable_id);
    if (func_idx == kNoIndex) {
        if (impl_->dyn_count.load(std::memory_order_acquire) == 0) return KILN_ERR_NOT_FOUND;
        std::shared_ptr<DynamicEntry> dyn;
        {
            std::lock_guard l(impl_->mu);
            const auto dit = impl_->dyn_by_stable.find(stable_id);
            if (dit == impl_->dyn_by_stable.end()) return KILN_ERR_NOT_FOUND;
            dyn = dit->second;
        }
        if (dyn->retired.load(std::memory_order_acquire) || dyn->frozen.load(std::memory_order_acquire))
            return KILN_ERR_UNAVAILABLE;
        if ((dyn->modes & KILN_GF_MODE_CALL) == 0) return KILN_GF_ERR_MODE_DENIED;
        if (!dyn->side_ok) return KILN_GF_ERR_WRONG_SIDE;
        if ((dyn->dyn_flags & KILN_GF_DYN_NATIVE_CALLABLE) == 0) return KILN_GF_ERR_INCOMPATIBLE_SIGNATURE;
        if (!impl_->owner_is_alive(dyn->provider_owner)) {
            dyn->frozen.store(true, std::memory_order_release);
            dyn->state_fast.store(KILN_GF_STATE_UNAVAILABLE, std::memory_order_release);
            return KILN_ERR_UNAVAILABLE;
        }
        const uint32_t st = dyn->state_fast.load(std::memory_order_acquire);
        if (st == KILN_GF_STATE_FAULTED) return KILN_GF_ERR_FAULTED;
        if (st != KILN_GF_STATE_RESOLVED && st != KILN_GF_STATE_HOOKED) return KILN_ERR_UNAVAILABLE;
        if (dyn->thread != KILN_GF_THREAD_ANY && impl_->env.on_thread &&
            !impl_->env.on_thread(impl_->env.ctx, dyn->thread)) {
            return KILN_ERR_WRONG_THREAD;
        }
        if (dyn->stack_args > 0 && !frame->stack) return KILN_ERR_INVALID_ARGUMENT;
        KilnResult rc = KILN_ERR_UNAVAILABLE;
        try {
            rc = dyn->call_fn(dyn->host_ctx, owner, dyn->stable_id, dyn->generation, frame);
        } catch (...) {
            rc = KILN_GF_ERR_FAULTED;
        }
        if (rc == KILN_OK) {
            dyn->call_count.fetch_add(1, std::memory_order_relaxed);
        } else if (rc == KILN_GF_ERR_FAULTED) {
            dyn->fault_count.fetch_add(1, std::memory_order_relaxed);
        }
        return rc;
    }
    const Impl::HotFunc& hf = impl_->hot_funcs[func_idx];

    if ((hf.modes & KILN_GF_MODE_CALL) == 0) return KILN_GF_ERR_MODE_DENIED;
    if (!hf.side_ok) return KILN_GF_ERR_WRONG_SIDE;
    if (hf.thread != 0 && !impl_->env.on_thread(impl_->env.ctx, hf.thread)) return KILN_ERR_WRONG_THREAD;

    if (hf.fake_raw.load(std::memory_order_acquire) != nullptr) [[unlikely]] {
        bool ran = false;
        const KilnResult frc = impl_->call_with_fake_slow(func_idx, frame, &ran);
        if (ran) {
            if (oa.advanced_mod && hf.stability != KILN_GF_STABILITY_ADVANCED) [[unlikely]] {
                impl_->note_mod_use_hot(func_idx, owner);
            }
            return frc;
        }
    }

    if (!impl_->func_capability_enabled(func_idx)) return KILN_ERR_UNAVAILABLE;
    uintptr_t target = hf.address_fast.load(std::memory_order_acquire);
    if (target == 0) [[unlikely]] {
        // First call after a (re)resolution: resolve_symbol may allocate or throw; that is "unavailable", never a throw.
        target = impl_->ensure_func_resolved_noexcept(func_idx);
        if (target == 0) return KILN_ERR_UNAVAILABLE;
    }
    if (hf.stack_args > 0 && !frame->stack) return KILN_ERR_INVALID_ARGUMENT;
    if (!impl_->env.call_with_frame) return KILN_ERR_UNAVAILABLE;

    if (oa.advanced_mod && hf.stability != KILN_GF_STABILITY_ADVANCED) [[unlikely]] {
        impl_->note_mod_use_hot(func_idx, owner);
    }
    impl_->count_call(func_idx);
    if (!impl_->env.call_with_frame(impl_->env.ctx, target, frame, hf.stack_args)) [[unlikely]] {
        impl_->cold_funcs[func_idx].fault_count.fetch_add(1, std::memory_order_relaxed);
        return KILN_GF_ERR_FAULTED;
    }
    return KILN_OK;
}

KilnResult GameFunctionsCore::call_ex(KilnOwner owner, uint32_t stable_id, KilnCallFrame* frame,
                                      int32_t below_priority, uint32_t flags) {
    if ((flags & ~kKnownCallExFlags) != 0) return KILN_ERR_INVALID_ARGUMENT;
    if ((flags & KILN_GF_CALL_EX_BYPASS_ALL) != 0 && (flags & KILN_GF_CALL_EX_DOWNSTREAM) != 0)
        return KILN_ERR_INVALID_ARGUMENT;
    if (flags == 0) return call(owner, stable_id, frame);

    if (!frame) return KILN_ERR_INVALID_ARGUMENT;
    const OwnerAccess oa = impl_->check_owner_access(owner);
    if (!oa.alive) return KILN_ERR_REVOKED;

    const uint32_t func_idx = impl_->find_func_idx(stable_id);
    if (func_idx == kNoIndex) {
        // Bypass flags (BYPASS_ALL / DOWNSTREAM) are visibly refused on dynamic community entries.
        if (impl_->dyn_count.load(std::memory_order_acquire) != 0) {
            std::lock_guard l(impl_->mu);
            if (impl_->dyn_by_stable.find(stable_id) != impl_->dyn_by_stable.end()) return KILN_GF_ERR_MODE_DENIED;
        }
        return KILN_ERR_NOT_FOUND;
    }
    const Impl::HotFunc& hf = impl_->hot_funcs[func_idx];

    if ((hf.modes & KILN_GF_MODE_CALL) == 0) return KILN_GF_ERR_MODE_DENIED;
    if (!hf.side_ok) return KILN_GF_ERR_WRONG_SIDE;
    if (hf.thread != 0 && !impl_->env.on_thread(impl_->env.ctx, hf.thread)) return KILN_ERR_WRONG_THREAD;
    if (hf.stack_args > 0 && !frame->stack) return KILN_ERR_INVALID_ARGUMENT;

    auto resolve_continuation_or_target = [&](KilnHandle* cont_link) -> uintptr_t {
        if (!impl_->func_capability_enabled(func_idx)) return 0;
        uintptr_t target = hf.address_fast.load(std::memory_order_acquire);
        if (target == 0) target = impl_->ensure_func_resolved_noexcept(func_idx);
        if (target == 0 || !impl_->env.call_with_frame) return 0;
        const KilnHandle entry_hook = hf.hook_handle.load(std::memory_order_acquire);
        const uintptr_t cont = (entry_hook != 0 && impl_->env.entry_continuation)
                                   ? impl_->env.entry_continuation(impl_->env.ctx, entry_hook)
                                   : 0;
        if (cont_link) *cont_link = cont != 0 ? entry_hook : 0;
        return cont != 0 ? cont : target;
    };

    if ((flags & KILN_GF_CALL_EX_BYPASS_ALL) != 0) {
        if (hf.fake_raw.load(std::memory_order_acquire) != nullptr) [[unlikely]] {
            ebr::ReadGuard guard;
            std::shared_ptr<FakeRecord> pinned;
            const FakeRecord* fake = nullptr;
            if (guard.active()) {
                fake = hf.fake_raw.load(ebr::kGuardedLoad);
            } else {
                std::lock_guard l(impl_->mu);
                pinned = impl_->cold_funcs[func_idx].fake;
                fake = pinned.get();
            }
            if (fake && fake->fn) {
                if (oa.advanced_mod && hf.stability != KILN_GF_STABILITY_ADVANCED) [[unlikely]] {
                    impl_->note_mod_use_hot(func_idx, owner);
                }
                impl_->count_call(func_idx);
                return fake->fn(frame, fake->user);
            }
        }
        KilnHandle cont_link = 0;
        const uintptr_t fn_addr = resolve_continuation_or_target(&cont_link);
        if (fn_addr == 0) return KILN_ERR_UNAVAILABLE;

        if (oa.advanced_mod && hf.stability != KILN_GF_STABILITY_ADVANCED) [[unlikely]] {
            impl_->note_mod_use_hot(func_idx, owner);
        }
        impl_->count_call(func_idx);
        Impl::CallerScope caller_scope(impl_->env, cont_link);
        if (!impl_->env.call_with_frame(impl_->env.ctx, fn_addr, frame, hf.stack_args)) [[unlikely]] {
            impl_->cold_funcs[func_idx].fault_count.fetch_add(1, std::memory_order_relaxed);
            return KILN_GF_ERR_FAULTED;
        }
        return KILN_OK;
    }

    // KILN_GF_CALL_EX_DOWNSTREAM
    ebr::ReadGuard fake_guard;
    std::shared_ptr<FakeRecord> pinned_fake_sp;
    const FakeRecord* fake = nullptr;
    if (hf.fake_raw.load(std::memory_order_acquire) != nullptr) [[unlikely]] {
        if (fake_guard.active()) {
            fake = hf.fake_raw.load(ebr::kGuardedLoad);
        } else {
            std::lock_guard l(impl_->mu);
            pinned_fake_sp = impl_->cold_funcs[func_idx].fake;
            fake = pinned_fake_sp.get();
        }
    }
    uintptr_t fn_addr = 0;
    if (!(fake && fake->fn)) {
        fn_addr = resolve_continuation_or_target(nullptr);
        if (fn_addr == 0) return KILN_ERR_UNAVAILABLE;
    }

    if (oa.advanced_mod && hf.stability != KILN_GF_STABILITY_ADVANCED) [[unlikely]] {
        impl_->note_mod_use_hot(func_idx, owner);
    }
    impl_->count_call(func_idx);
    return impl_->dispatch_entry_impl(func_idx, frame, 0, OrigMode::DirectTarget, fn_addr, true, below_priority, fake);
}

KilnResult GameFunctionsCore::prepare_call(KilnOwner owner, uint32_t stable_id, int32_t below_priority, uint32_t flags,
                                           uintptr_t* out_target) {
    if (!out_target) return KILN_ERR_INVALID_ARGUMENT;
    *out_target = 0;
    if ((flags & ~kKnownCallExFlags) != 0) return KILN_ERR_INVALID_ARGUMENT;
    if ((flags & KILN_GF_CALL_EX_BYPASS_ALL) != 0 && (flags & KILN_GF_CALL_EX_DOWNSTREAM) != 0)
        return KILN_ERR_INVALID_ARGUMENT;

    const OwnerAccess oa = impl_->check_owner_access(owner);
    if (!oa.alive) return KILN_ERR_REVOKED;

    const uint32_t func_idx = impl_->find_func_idx(stable_id);
    if (func_idx == kNoIndex) {
        if (impl_->dyn_count.load(std::memory_order_acquire) == 0) return KILN_ERR_NOT_FOUND;
        std::shared_ptr<DynamicEntry> dyn;
        {
            std::lock_guard l(impl_->mu);
            const auto dit = impl_->dyn_by_stable.find(stable_id);
            if (dit == impl_->dyn_by_stable.end()) return KILN_ERR_NOT_FOUND;
            dyn = dit->second;
        }
        if (flags != 0) return KILN_GF_ERR_MODE_DENIED;
        if (dyn->retired.load(std::memory_order_acquire) || dyn->frozen.load(std::memory_order_acquire))
            return KILN_ERR_UNAVAILABLE;
        if ((dyn->modes & KILN_GF_MODE_CALL) == 0) return KILN_GF_ERR_MODE_DENIED;
        if (!dyn->side_ok) return KILN_GF_ERR_WRONG_SIDE;
        if ((dyn->dyn_flags & KILN_GF_DYN_NATIVE_CALLABLE) == 0) return KILN_GF_ERR_INCOMPATIBLE_SIGNATURE;
        if (!impl_->owner_is_alive(dyn->provider_owner)) return KILN_ERR_UNAVAILABLE;
        const uint32_t st = dyn->state_fast.load(std::memory_order_acquire);
        if (st == KILN_GF_STATE_FAULTED) return KILN_GF_ERR_FAULTED;
        if (st != KILN_GF_STATE_RESOLVED && st != KILN_GF_STATE_HOOKED) return KILN_ERR_UNAVAILABLE;
        if (dyn->thread != KILN_GF_THREAD_ANY && impl_->env.on_thread &&
            !impl_->env.on_thread(impl_->env.ctx, dyn->thread)) {
            return KILN_ERR_WRONG_THREAD;
        }
        // Dynamic entries never expose a direct native address; callers must route through call().
        return KILN_GF_ERR_USE_SLOW_CALL;
    }
    const Impl::HotFunc& hf = impl_->hot_funcs[func_idx];

    if ((hf.modes & KILN_GF_MODE_CALL) == 0) return KILN_GF_ERR_MODE_DENIED;
    if (!hf.side_ok) return KILN_GF_ERR_WRONG_SIDE;
    if (hf.thread != 0 && !impl_->env.on_thread(impl_->env.ctx, hf.thread)) return KILN_ERR_WRONG_THREAD;

    if (hf.fake_raw.load(std::memory_order_acquire) != nullptr) [[unlikely]] {
        return KILN_GF_ERR_USE_SLOW_CALL;
    }
    if (!impl_->func_capability_enabled(func_idx)) return KILN_ERR_UNAVAILABLE;

    uintptr_t target = hf.address_fast.load(std::memory_order_acquire);
    if (target == 0) [[unlikely]] {
        target = impl_->ensure_func_resolved_noexcept(func_idx);
        if (target == 0) return KILN_ERR_UNAVAILABLE;
    }

    if (flags == 0) [[likely]] {
        if (oa.advanced_mod && hf.stability != KILN_GF_STABILITY_ADVANCED) [[unlikely]] {
            impl_->note_mod_use_hot(func_idx, owner);
        }
        impl_->count_call(func_idx);
        *out_target = target;
        return KILN_OK;
    }

    if ((flags & KILN_GF_CALL_EX_DOWNSTREAM) != 0 && hf.live_subs.load(std::memory_order_acquire) != 0) {
        if (impl_->has_downstream_subs_slow(func_idx, below_priority)) {
            return KILN_GF_ERR_USE_SLOW_CALL;
        }
    }

    // BYPASS_ALL, or DOWNSTREAM with 0 live downstream subscribers: return continuation (or target if unhooked).
    uintptr_t call_addr = target;
    const KilnHandle entry_hook = hf.hook_handle.load(std::memory_order_acquire);
    if (entry_hook != 0 && impl_->env.entry_continuation) {
        const uintptr_t cont = impl_->env.entry_continuation(impl_->env.ctx, entry_hook);
        if (cont != 0) {
            // call_ex runs the continuation with caller 0 set for the links behind it (CallerScope); a direct call of
            // it cannot, so with links downstream (they would read this thread's stale caller) use the slow path.
            if (impl_->env.exchange_caller && impl_->env.continuation_has_links &&
                impl_->env.continuation_has_links(impl_->env.ctx, entry_hook)) [[unlikely]] {
                return KILN_GF_ERR_USE_SLOW_CALL;
            }
            call_addr = cont;
        }
    }
    if (oa.advanced_mod && hf.stability != KILN_GF_STABILITY_ADVANCED) [[unlikely]] {
        impl_->note_mod_use_hot(func_idx, owner);
    }
    impl_->count_call(func_idx);
    *out_target = call_addr;
    return KILN_OK;
}

void GameFunctionsCore::note_call_fault(uint32_t stable_id, uintptr_t target, unsigned long code) noexcept {
    const uint32_t func_idx = impl_->find_func_idx(stable_id);
    if (func_idx != kNoIndex) {
        impl_->cold_funcs[func_idx].fault_count.fetch_add(1, std::memory_order_relaxed);
    }
    if (impl_->env.log_call_fault) {
        try {
            impl_->env.log_call_fault(impl_->env.ctx, target, code);
        } catch (...) {
        }
    }
}

KilnResult GameFunctionsCore::call_original(KilnGameFuncCall* call) {
    if (!call || !call->reserved) return KILN_ERR_INVALID_ARGUMENT;
    OrigContext* found = nullptr;
    for (OrigContext* cur = t_orig_top; cur != nullptr; cur = cur->prev) {
        if (cur == call->reserved) {
            found = cur;
            break;
        }
    }
    if (!found || found->magic != OrigContext::kMagic || found->core != this ||
        found->expected_call != call || found->frame != call->frame) {
        return KILN_ERR_INVALID_ARGUMENT;
    }
    if (found->called) return found->orig_rc;
    found->called = true;
    call->flags |= KILN_GF_CALL_ORIG_CALLED;
    struct InOriginalGuard {
        volatile bool& flag;
        explicit InOriginalGuard(volatile bool& f) noexcept : flag(f) { flag = true; }
        ~InOriginalGuard() { flag = false; }
    } orig_guard(found->in_original);
    const KilnResult rc = (found->orig_mode == OrigMode::DynamicHost)
                              ? (found->dyn_orig_fn ? found->dyn_orig_fn(found->dyn_orig_ctx, found->frame)
                                                    : KILN_ERR_UNAVAILABLE)
                              : impl_->run_original(found->func_idx, found->fake, found->frame, found->orig_mode,
                                                    found->direct_target, found->nstack);
    found->orig_rc = rc;
    found->saved_rax = found->frame->rax;
    std::memcpy(&found->saved_xmm0r, found->frame->xmm0r, sizeof(found->saved_xmm0r));
    return rc;
}

// ---- Direct Dispatch Entry Points -----------------------------------------------------------------------------------

KilnResult GameFunctionsCore::dispatch_entry(uint32_t func_idx, KilnCallFrame* frame, uintptr_t caller) {
    return impl_->dispatch_entry_impl(func_idx, frame, caller, OrigMode::LiveHook);
}

void GameFunctionsCore::dispatch_tap(uint32_t func_idx, uint32_t tap_idx, KilnRegisters* regs, uintptr_t caller) {
    if (func_idx >= impl_->num_funcs || !regs) return;
    const auto& cf = impl_->cold_funcs[func_idx];
    if (tap_idx >= cf.tap_count) return;
    const uint32_t flat = cf.tap_offset + tap_idx;
    impl_->dispatch_tap_hot(impl_->hot_taps[flat], flat, regs, caller);
}

// ---- Test Seams -----------------------------------------------------------------------------------------------------

KilnResult GameFunctionsCore::set_fake(uint32_t stable_id, KilnGameFuncFakeFn fn, void* user, KilnHandle* out) {
    if (!fn || !out) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t func_idx = impl_->find_func_idx(stable_id);
    if (func_idx == kNoIndex) {
        if (impl_->dyn_count.load(std::memory_order_acquire) != 0) {
            std::lock_guard l(impl_->mu);
            if (impl_->dyn_by_stable.find(stable_id) != impl_->dyn_by_stable.end()) return KILN_GF_ERR_MODE_DENIED;
        }
        return KILN_ERR_NOT_FOUND;
    }

    std::shared_ptr<FakeRecord> old_fake;
    KilnHandle h = 0;
    {
        std::lock_guard l(impl_->mu);
        auto& hf = impl_->hot_funcs[func_idx];
        auto& cf = impl_->cold_funcs[func_idx];
        h = impl_->next_handle++;
        if (cf.fake) {
            impl_->fake_handles.erase(cf.fake->handle);
            old_fake = std::move(cf.fake);
        }
        cf.fake = std::make_shared<FakeRecord>(FakeRecord{h, fn, user});
        hf.fake_raw.store(cf.fake.get(), std::memory_order_seq_cst);
        impl_->fake_handles.emplace(h, func_idx);
    }
    ebr::retire(std::move(old_fake));
    *out = h;
    return KILN_OK;
}

KilnResult GameFunctionsCore::clear_fake(KilnHandle h) {
    if (h == 0) return KILN_ERR_NOT_FOUND;
    std::shared_ptr<FakeRecord> old_fake;
    {
        std::lock_guard l(impl_->mu);
        const auto it = impl_->fake_handles.find(h);
        if (it == impl_->fake_handles.end()) return KILN_ERR_NOT_FOUND;
        auto& hf = impl_->hot_funcs[it->second];
        auto& cf = impl_->cold_funcs[it->second];
        if (cf.fake && cf.fake->handle == h) {
            old_fake = std::move(cf.fake);
            hf.fake_raw.store(nullptr, std::memory_order_seq_cst);
        }
        impl_->fake_handles.erase(it);
    }
    ebr::retire(std::move(old_fake));
    return KILN_OK;
}

KilnResult GameFunctionsCore::invoke_hook_for_test(uint32_t stable_id, KilnCallFrame* frame, uintptr_t caller) {
    if (!frame) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t func_idx = impl_->find_func_idx(stable_id);
    if (func_idx == kNoIndex) {
        if (impl_->dyn_count.load(std::memory_order_acquire) != 0) {
            std::lock_guard l(impl_->mu);
            if (impl_->dyn_by_stable.find(stable_id) != impl_->dyn_by_stable.end()) return KILN_GF_ERR_MODE_DENIED;
        }
        return KILN_ERR_NOT_FOUND;
    }
    if (impl_->hot_funcs[func_idx].stack_args > 0 && !frame->stack) return KILN_ERR_INVALID_ARGUMENT;
    return impl_->dispatch_entry_impl(func_idx, frame, caller, OrigMode::TestNoop);
}

KilnResult GameFunctionsCore::trigger_tap_for_test(uint32_t stable_id, uint32_t tap_index, KilnRegisters* regs,
                                                   uintptr_t caller) {
    if (!regs) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t func_idx = impl_->find_func_idx(stable_id);
    if (func_idx == kNoIndex) return KILN_ERR_NOT_FOUND;
    const auto& cf = impl_->cold_funcs[func_idx];
    if (tap_index >= cf.tap_count) return KILN_ERR_NOT_FOUND;
    const uint32_t flat = cf.tap_offset + tap_index;
    impl_->dispatch_tap_hot(impl_->hot_taps[flat], flat, regs, caller);
    return KILN_OK;
}

// ---- Diagnostics & Reporting ----------------------------------------------------------------------------------------

std::string GameFunctionsCore::resolve_address_string(uintptr_t addr) {
    if (addr == 0) return {};
    std::lock_guard l(impl_->mu);

    // 1. Exact function entry match
    for (uint32_t i = 0; i < impl_->num_funcs; ++i) {
        const auto& cf = impl_->cold_funcs[i];
        if (cf.address != 0 && cf.address == addr) return cf.id;
    }
    // 2. Exact tap address match
    for (uint32_t i = 0; i < impl_->num_funcs; ++i) {
        const auto& cf = impl_->cold_funcs[i];
        for (uint32_t t = 0; t < cf.tap_count; ++t) {
            const auto& ct = impl_->cold_taps[cf.tap_offset + t];
            if (ct.address != 0 && ct.address == addr) return cf.id + "#" + ct.name;
        }
    }
    // 3. Closest preceding registered function within kFuncBodyWindow
    const Impl::ColdFunc* best = nullptr;
    uintptr_t best_diff = kFuncBodyWindow;
    for (uint32_t i = 0; i < impl_->num_funcs; ++i) {
        const auto& cf = impl_->cold_funcs[i];
        if (cf.address != 0 && addr > cf.address) {
            const uintptr_t diff = addr - cf.address;
            if (diff < best_diff) {
                best_diff = diff;
                best = &cf;
            }
        }
    }
    if (best) return best->id + "+" + hex_str(best_diff);
    return {};
}

std::string GameFunctionsCore::resolve_symbol_label(std::string_view symbol) {
    if (symbol.empty()) return {};
    const std::string key(symbol);
    if (const auto it = impl_->by_symbol.find(key); it != impl_->by_symbol.end()) {
        return impl_->cold_funcs[it->second].id;
    }
    if (const auto it = impl_->tap_by_symbol.find(key); it != impl_->tap_by_symbol.end()) {
        const auto& cf = impl_->cold_funcs[it->second.first];
        const auto& ct = impl_->cold_taps[cf.tap_offset + it->second.second];
        return cf.id + "#" + ct.name;
    }
    return {};
}

KilnResult GameFunctionsCore::resolve_address(uintptr_t addr, char* buf, size_t cap, size_t* out_len) {
    if (!buf && cap > 0) return KILN_ERR_INVALID_ARGUMENT;
    const std::string label = resolve_address_string(addr);
    if (label.empty()) {
        if (out_len) *out_len = 0;
        if (buf && cap > 0) buf[0] = '\0';
        return KILN_ERR_NOT_FOUND;
    }
    return copy_out(label, buf, cap, out_len);
}

std::string GameFunctionsCore::report_json_string(std::vector<game_functions::NonAdvancedUseSummary>* summaries) {
    using ojson = nlohmann::ordered_json;

    // Evaluate capability flags and dynamic provider liveness outside mu_ so env callbacks never run under lock.
    std::vector<bool> fn_caps(impl_->num_funcs, true);
    std::vector<bool> tap_caps(impl_->num_taps, true);
    for (uint32_t i = 0; i < impl_->num_funcs; ++i) {
        fn_caps[i] = impl_->func_capability_enabled(i);
    }
    for (uint32_t flat = 0; flat < impl_->num_taps; ++flat) {
        tap_caps[flat] = impl_->tap_capability_enabled(flat);
    }
    std::vector<std::shared_ptr<DynamicEntry>> dyn_snap;
    if (impl_->dyn_count.load(std::memory_order_acquire) != 0) {
        std::lock_guard l(impl_->mu);
        dyn_snap = impl_->dyn_list;
    }
    std::vector<bool> dyn_alive(dyn_snap.size(), true);
    for (size_t di = 0; di < dyn_snap.size(); ++di) {
        dyn_alive[di] = impl_->owner_is_alive(dyn_snap[di]->provider_owner);
    }
    // The wrappers in the order they run, by function. The order is kiln.hooks', asked outside mu_.
    std::vector<Impl::Wrap> wrap_snap;
    {
        std::lock_guard l(impl_->mu);
        wrap_snap = impl_->wraps;
    }
    std::map<uint32_t, std::vector<const Impl::Wrap*>> wrap_rows;
    {
        std::map<uintptr_t, std::pair<bool, std::vector<KilnHandle>>> chains;  // target -> known, links in order
        std::map<KilnHandle, size_t> place;
        for (const auto& w : wrap_snap) {
            if (w.call_idx != kNoIndex) continue;  // a named call's: listed with its call below
            auto [it, fresh] = chains.try_emplace(w.target);
            auto& [known, links] = it->second;
            if (fresh) {
                known = impl_->env.chain_order && impl_->env.chain_order(impl_->env.ctx, w.target, &links);
                for (size_t i = 0; known && i < links.size(); ++i) place[links[i]] = i;
            }
            // A link kiln.hooks no longer has (its fn installed again, or taken out there) is not a wrapper any more.
            if (known && !place.count(w.link)) continue;
            wrap_rows[w.func_idx].push_back(&w);
        }
        for (auto& [fi, rows] : wrap_rows) {
            std::sort(rows.begin(), rows.end(), [&](const Impl::Wrap* a, const Impl::Wrap* b) {
                const auto pa = place.find(a->link), pb = place.find(b->link);
                if (pa != place.end() && pb != place.end()) return pa->second < pb->second;
                if (a->priority != b->priority) return a->priority > b->priority;
                return a->handle < b->handle;
            });
        }
    }

    uint64_t cnt_registered = impl_->num_funcs;
    uint64_t cnt_resolved = 0;
    uint64_t cnt_hooked = 0;
    uint64_t cnt_subscribers = 0;
    uint64_t cnt_overrides = 0;
    uint64_t cnt_conflicts = 0;
    uint64_t cnt_calls = 0;
    uint64_t cnt_faults = 0;
    uint64_t cnt_wrappers = 0;

    ojson jfuncs = ojson::array();
    ojson jconflicts = ojson::array();
    ojson jnonadv = ojson::array();

    // The named calls someone wraps or could not wrap, by function (all outside mu_: call_places asks the host).
    std::map<uint32_t, ojson> call_rows;
    for (uint32_t ci = 0; ci < impl_->calls.size(); ++ci) {
        const Impl::ColdCall& cc = impl_->calls[ci];
        std::vector<Impl::ColdCall::Refused> refused;
        {
            std::lock_guard l(impl_->mu);
            refused = cc.refused;
        }
        const std::vector<Impl::Wrap> rows = impl_->call_wraps(ci);
        if (rows.empty() && refused.empty()) continue;
        uintptr_t site = 0, callee = 0;
        std::string why = impl_->call_places(ci, &site, &callee);
        if (why.empty() && impl_->env.call_blocker) why = impl_->env.call_blocker(impl_->env.ctx, site, callee);
        const uint32_t to = impl_->find_func_idx(cc.desc.callee_id);
        ojson jc;
        jc["name"] = cc.name;
        jc["displayName"] = cc.display_name;
        jc["symbol"] = cc.symbol;
        jc["callee"] = to == kNoIndex ? std::string() : impl_->cold_funcs[to].id;
        jc["available"] = why.empty();
        if (!why.empty()) jc["reason"] = why;
        ojson jw = ojson::array();
        for (const Impl::Wrap& w : rows)
            jw.push_back({{"owner", w.owner_name},
                          {"priority", w.priority},
                          {"newestFirst", w.newest_first},
                          {"label", w.label}});
        cnt_wrappers += jw.size();
        jc["wrappers"] = std::move(jw);
        if (!refused.empty()) {
            ojson jr = ojson::array(), losers = ojson::array();
            for (const auto& r : refused) {
                jr.push_back({{"mod", r.mod}, {"reason", r.why}});
                losers.push_back({{"owner", r.mod}, {"label", cc.name}});
            }
            jc["refused"] = std::move(jr);
            ++cnt_conflicts;
            jconflicts.push_back({{"function", impl_->cold_funcs[cc.func_idx].id},
                                  {"displayName", cc.display_name},
                                  {"symbol", cc.symbol},
                                  {"kind", "call"},
                                  {"call", cc.name},
                                  {"winner", ""},
                                  {"winnerLabel", ""},
                                  {"losers", std::move(losers)},
                                  {"reason", refused.back().why}});
        }
        call_rows[cc.func_idx].push_back(std::move(jc));
    }

    {
        std::lock_guard l(impl_->mu);
        if (summaries) impl_->use_log.drain_summaries(*summaries);
        for (uint32_t i = 0; i < impl_->num_funcs; ++i) {
            const auto& cf = impl_->cold_funcs[i];
            if (!cf.non_adv_users.empty()) {
                const char* tier = stability_name_of(cf.desc.stability);
                for (const std::string& who : cf.non_adv_users) {
                    jnonadv.push_back({
                        {"mod", who},
                        {"function", cf.id},
                        {"tier", tier},
                        {"message",
                         who + " uses " + cf.id + ", which is " + tier + ": it may change in any Kiln release."},
                    });
                }
            }
            if (cf.address != 0) ++cnt_resolved;
            if (cf.hooked) ++cnt_hooked;

            const uint64_t fcalls = impl_->calls_of(i);
            const uint64_t ffaults = cf.fault_count.load(std::memory_order_relaxed);
            cnt_calls += fcalls;
            cnt_faults += ffaults;

            std::vector<const SubRecord*> active_subs;
            std::vector<const SubRecord*> active_overrides;
            for (const auto& s : cf.subs) {
                if (!s->active.load(std::memory_order_acquire)) continue;
                active_subs.push_back(s.get());
                if (s->phase == KILN_GF_PHASE_OVERRIDE) active_overrides.push_back(s.get());
            }
            std::sort(active_overrides.begin(), active_overrides.end(),
                      [](const SubRecord* a, const SubRecord* b) { return a->seq < b->seq; });

            cnt_subscribers += active_subs.size();
            cnt_overrides += active_overrides.size();

            const bool has_conflict = active_overrides.size() >= 2;
            if (has_conflict) {
                ++cnt_conflicts;
                const SubRecord* win = active_overrides.back();
                ojson losers = ojson::array();
                for (size_t k = 0; k + 1 < active_overrides.size(); ++k) {
                    losers.push_back({{"owner", active_overrides[k]->owner_name},
                                      {"label", active_overrides[k]->label}});
                }
                jconflicts.push_back({
                    {"function", cf.id},
                    {"displayName", cf.display_name},
                    {"symbol", cf.symbol},
                    {"kind", "override"},
                    {"winner", win->owner_name},
                    {"winnerLabel", win->label},
                    {"losers", std::move(losers)},
                });
            }

            ojson jtaps = ojson::array();
            bool any_tap_active = false;
            for (uint32_t ti = 0; ti < cf.tap_count; ++ti) {
                const uint32_t flat = cf.tap_offset + ti;
                const auto& ct = impl_->cold_taps[flat];
                if (ct.hooked) ++cnt_hooked;
                const uint64_t tfaults = ct.fault_count.load(std::memory_order_relaxed);
                cnt_faults += tfaults;

                ojson jtsubs = ojson::array();
                for (const auto& ts : ct.subs) {
                    if (!ts->active.load(std::memory_order_acquire)) continue;
                    ++cnt_subscribers;
                    jtsubs.push_back({
                        {"owner", ts->owner_name},
                        {"mode", tap_mode_name_of(ts->mode)},
                        {"priority", ts->priority},
                        {"label", ts->label},
                    });
                }
                if (ct.hooked || !jtsubs.empty() || tfaults > 0) {
                    any_tap_active = true;
                    ojson jt;
                    jt["name"] = ct.name;
                    jt["symbol"] = ct.symbol;
                    jt["mode"] = tap_mode_name_of(ct.desc.mode);
                    jt["state"] = state_name_of(impl_->compute_tap_state(flat, tap_caps[flat]));
                    if (ct.rva != 0) jt["rva"] = hex_str(ct.rva);
                    jt["hooked"] = ct.hooked;
                    jt["faults"] = tfaults;
                    jt["subscribers"] = std::move(jtsubs);
                    jtaps.push_back(std::move(jt));
                }
            }

            ojson jwraps = ojson::array();
            if (const auto wit = wrap_rows.find(i); wit != wrap_rows.end()) {
                for (const Impl::Wrap* w : wit->second) {
                    jwraps.push_back({
                        {"owner", w->owner_name},
                        {"priority", w->priority},
                        {"newestFirst", w->newest_first},
                        {"label", w->label},
                    });
                }
                cnt_wrappers += jwraps.size();
            }

            const auto cit = call_rows.find(i);
            if (cf.hooked || !active_subs.empty() || fcalls > 0 || ffaults > 0 || has_conflict || any_tap_active ||
                !jwraps.empty() || cit != call_rows.end()) {
                ojson jsubs = ojson::array();
                for (const SubRecord* s : active_subs) {
                    jsubs.push_back({
                        {"owner", s->owner_name},
                        {"phase", phase_name_of(s->phase)},
                        {"priority", s->priority},
                        {"label", s->label},
                    });
                }
                ojson jf;
                jf["id"] = cf.id;
                jf["stableId"] = cf.desc.stable_id;
                jf["displayName"] = cf.display_name;
                jf["symbol"] = cf.symbol;
                jf["capability"] = cf.capability;
                jf["side"] = side_name_of(cf.desc.side);
                jf["stability"] = stability_name_of(cf.desc.stability);
                jf["state"] = state_name_of(impl_->compute_func_state(i, fn_caps[i]));
                if (cf.rva != 0) jf["rva"] = hex_str(cf.rva);
                jf["hooked"] = cf.hooked;
                jf["calls"] = fcalls;
                jf["faults"] = ffaults;
                jf["subscribers"] = std::move(jsubs);
                if (!jwraps.empty()) jf["wrappers"] = std::move(jwraps);
                // ("calls" above is the call count)
                if (cit != call_rows.end()) jf["callPoints"] = std::move(cit->second);
                if (!jtaps.empty()) jf["taps"] = std::move(jtaps);
                jfuncs.push_back(std::move(jf));
            }
        }

        // Dynamic community game functions live in the same registry and report_json stream.
        for (size_t di = 0; di < dyn_snap.size(); ++di) {
            const auto& e = *dyn_snap[di];
            if (e.retired.load(std::memory_order_acquire)) continue;
            ++cnt_registered;
            const uint32_t st = Impl::compute_dynamic_state(e, e.summary_state, dyn_alive[di]);
            const bool avail = (st == KILN_GF_STATE_RESOLVED || st == KILN_GF_STATE_HOOKED);
            if (avail) ++cnt_resolved;
            if (st == KILN_GF_STATE_HOOKED) ++cnt_hooked;

            const uint64_t fcalls = e.call_count.load(std::memory_order_relaxed);
            const uint64_t ffaults = e.fault_count.load(std::memory_order_relaxed);
            cnt_calls += fcalls;
            cnt_faults += ffaults;
            cnt_subscribers += e.subscriber_count;
            cnt_overrides += e.override_count;

            const bool has_conflict = avail && e.overrides.size() >= 2;
            if (has_conflict) {
                ++cnt_conflicts;
                const auto& win = e.overrides.back();
                ojson losers = ojson::array();
                for (size_t k = 0; k + 1 < e.overrides.size(); ++k) {
                    losers.push_back({{"owner", e.overrides[k].owner}, {"label", e.overrides[k].label}});
                }
                jconflicts.push_back({
                    {"function", e.id},
                    {"displayName", e.display_name},
                    {"symbol", ""},
                    {"kind", "override"},
                    {"winner", win.owner},
                    {"winnerLabel", win.label},
                    {"losers", std::move(losers)},
                });
            }

            ojson jsubs = ojson::array();
            for (const auto& s : e.subscribers) {
                jsubs.push_back({
                    {"owner", s.owner},
                    {"phase", phase_name_of(s.phase)},
                    {"priority", s.priority},
                    {"label", s.label},
                });
            }
            ojson jf;
            jf["id"] = e.id;
            jf["stableId"] = e.stable_id;
            jf["displayName"] = e.display_name;
            jf["symbol"] = "";
            jf["capability"] = "";
            jf["side"] = side_name_of(e.side);
            jf["stability"] = "community";
            jf["owner"] = e.owner_id;
            if (!e.version.empty()) jf["version"] = e.version;
            jf["state"] = state_name_of(st);
            jf["hooked"] = (st == KILN_GF_STATE_HOOKED);
            jf["calls"] = fcalls;
            jf["faults"] = ffaults;
            jf["subscribers"] = std::move(jsubs);
            jfuncs.push_back(std::move(jf));
        }
    }

    ojson doc;
    doc["format"] = 1;
    doc["counts"] = {
        {"registered", cnt_registered},
        {"resolved", cnt_resolved},
        {"hooked", cnt_hooked},
        {"subscribers", cnt_subscribers},
        {"overrides", cnt_overrides},
        {"conflicts", cnt_conflicts},
        {"calls", cnt_calls},
        {"faults", cnt_faults},
        {"wrappers", cnt_wrappers},
    };
    doc["functions"] = std::move(jfuncs);
    doc["conflicts"] = std::move(jconflicts);
    if (!jnonadv.empty()) doc["nonAdvancedUses"] = std::move(jnonadv);
    return doc.dump(-1, ' ', false, ojson::error_handler_t::replace);
}

KilnResult GameFunctionsCore::report_json(char* buf, size_t cap, size_t* out_len) {
    if (!buf && cap > 0) return KILN_ERR_INVALID_ARGUMENT;
    return copy_out(report_json_string(), buf, cap, out_len);
}

// ---- Bound C ABI Table Helper ---------------------------------------------------------------------------------------

namespace {

inline GameFunctionsCore* active_core() noexcept { return g_bound_core.load(std::memory_order_acquire); }

KilnResult KILN_CALL b_find(KilnStr id, KilnGameFuncInfo* out) {
    auto* c = active_core();
    return c ? c->find(id, out) : KILN_ERR_UNAVAILABLE;
}
KilnResult KILN_CALL b_find_by_symbol(KilnStr sym, KilnGameFuncInfo* out) {
    auto* c = active_core();
    return c ? c->find_by_symbol(sym, out) : KILN_ERR_UNAVAILABLE;
}
KilnResult KILN_CALL b_info(uint32_t sid, KilnGameFuncInfo* out) {
    auto* c = active_core();
    return c ? c->info(sid, out) : KILN_ERR_UNAVAILABLE;
}
uint32_t KILN_CALL b_count(void) {
    auto* c = active_core();
    return c ? c->count() : 0u;
}
KilnResult KILN_CALL b_at(uint32_t index, KilnGameFuncInfo* out) {
    auto* c = active_core();
    return c ? c->at(index, out) : KILN_ERR_UNAVAILABLE;
}
KilnResult KILN_CALL b_tap_info(uint32_t sid, uint32_t ti, KilnGameFuncTapInfo* out) {
    auto* c = active_core();
    return c ? c->tap_info(sid, ti, out) : KILN_ERR_UNAVAILABLE;
}
KilnResult KILN_CALL b_subscribe(KilnOwner o, const KilnGameFuncSubDesc* d, KilnGameFuncFn fn, void* u,
                                 KilnHandle* out) {
    auto* c = active_core();
    return c ? c->subscribe(o, d, fn, u, out) : KILN_ERR_UNAVAILABLE;
}
KilnResult KILN_CALL b_subscribe_tap(KilnOwner o, const KilnGameFuncTapDesc* d, KilnGameTapFn fn, void* u,
                                     KilnHandle* out) {
    auto* c = active_core();
    return c ? c->subscribe_tap(o, d, fn, u, out) : KILN_ERR_UNAVAILABLE;
}
KilnResult KILN_CALL b_unsubscribe(KilnHandle h) {
    auto* c = active_core();
    return c ? c->unsubscribe(h) : KILN_ERR_UNAVAILABLE;
}
uint32_t KILN_CALL b_revoke_owner(KilnOwner o) {
    auto* c = active_core();
    return c ? c->revoke_owner(o) : 0u;
}
KilnResult KILN_CALL b_call(KilnOwner o, uint32_t sid, KilnCallFrame* f) {
    auto* c = active_core();
    return c ? c->call(o, sid, f) : KILN_ERR_UNAVAILABLE;
}
KilnResult KILN_CALL b_call_original(KilnGameFuncCall* call) {
    auto* c = active_core();
    return c ? c->call_original(call) : KILN_ERR_UNAVAILABLE;
}
KilnResult KILN_CALL b_set_fake(uint32_t sid, KilnGameFuncFakeFn fn, void* u, KilnHandle* out) {
    auto* c = active_core();
    return c ? c->set_fake(sid, fn, u, out) : KILN_ERR_UNAVAILABLE;
}
KilnResult KILN_CALL b_clear_fake(KilnHandle h) {
    auto* c = active_core();
    return c ? c->clear_fake(h) : KILN_ERR_UNAVAILABLE;
}
KilnResult KILN_CALL b_invoke_hook_for_test(uint32_t sid, KilnCallFrame* f, uintptr_t caller) {
    auto* c = active_core();
    return c ? c->invoke_hook_for_test(sid, f, caller) : KILN_ERR_UNAVAILABLE;
}
KilnResult KILN_CALL b_trigger_tap_for_test(uint32_t sid, uint32_t ti, KilnRegisters* r, uintptr_t caller) {
    auto* c = active_core();
    return c ? c->trigger_tap_for_test(sid, ti, r, caller) : KILN_ERR_UNAVAILABLE;
}
KilnResult KILN_CALL b_resolve_address(uintptr_t addr, char* buf, size_t cap, size_t* out_len) {
    auto* c = active_core();
    return c ? c->resolve_address(addr, buf, cap, out_len) : KILN_ERR_UNAVAILABLE;
}
KilnResult KILN_CALL b_report_json(char* buf, size_t cap, size_t* out_len) {
    auto* c = active_core();
    return c ? c->report_json(buf, cap, out_len) : KILN_ERR_UNAVAILABLE;
}
KilnResult KILN_CALL b_call_ex(KilnOwner o, uint32_t sid, KilnCallFrame* f, int32_t below_priority, uint32_t flags) {
    auto* c = active_core();
    return c ? c->call_ex(o, sid, f, below_priority, flags) : KILN_ERR_UNAVAILABLE;
}
uint32_t KILN_CALL b_state(uint32_t sid) {
    auto* c = active_core();
    return c ? c->state(sid) : KILN_GF_STATE_UNRESOLVED;
}
uint32_t KILN_CALL b_tap_state(uint32_t sid, uint32_t ti) {
    auto* c = active_core();
    return c ? c->tap_state(sid, ti) : KILN_GF_STATE_UNRESOLVED;
}
uintptr_t KILN_CALL b_address(uint32_t sid) {
    auto* c = active_core();
    return c ? c->address(sid) : 0;
}
uintptr_t KILN_CALL b_tap_address(uint32_t sid, uint32_t ti) {
    auto* c = active_core();
    return c ? c->tap_address(sid, ti) : 0;
}
KilnResult KILN_CALL b_prepare_call(KilnOwner o, uint32_t sid, int32_t below_priority, uint32_t flags,
                                    uintptr_t* out_target) {
    auto* c = active_core();
    return c ? c->prepare_call(o, sid, below_priority, flags, out_target) : KILN_ERR_UNAVAILABLE;
}
KilnResult KILN_CALL b_wrap(KilnOwner o, uint32_t sid, const KilnHookOrder* order, void* fn, void** original,
                            KilnHandle* out) {
    auto* c = active_core();
    return c ? c->wrap(o, sid, order, fn, original, out) : KILN_ERR_UNAVAILABLE;
}
KilnResult KILN_CALL b_wrap_call(KilnOwner o, KilnStr name, const KilnHookOrder* order, void* fn, void** original,
                                 KilnHandle* out) {
    auto* c = active_core();
    return c ? c->wrap_call(o, name, order, fn, original, out) : KILN_ERR_UNAVAILABLE;
}
KilnResult KILN_CALL b_find_call(KilnStr name, KilnGameCallPointInfo* out) {
    auto* c = active_core();
    return c ? c->find_call(name, out) : KILN_ERR_UNAVAILABLE;
}
KilnResult KILN_CALL b_call_at(uint32_t sid, uint32_t index, KilnGameCallPointInfo* out) {
    auto* c = active_core();
    return c ? c->call_at(sid, index, out) : KILN_ERR_UNAVAILABLE;
}
KilnResult KILN_CALL b_call_link(KilnStr name, uint32_t index, KilnGameCallPointLink* out) {
    auto* c = active_core();
    return c ? c->call_link(name, index, out) : KILN_ERR_UNAVAILABLE;
}
void KILN_CALL b_note_call_fault(uint32_t sid, uintptr_t target, unsigned long code) {
    auto* c = active_core();
    if (c) c->note_call_fault(sid, target, code);
}

const KilnGateFunctionsApi kBoundTable = {
    {sizeof(KilnGateFunctionsApi), KILN_GATE_FUNCTIONS_VERSION},
    &b_find,
    &b_find_by_symbol,
    &b_info,
    &b_count,
    &b_at,
    &b_tap_info,
    &b_subscribe,
    &b_subscribe_tap,
    &b_unsubscribe,
    &b_revoke_owner,
    &b_call,
    &b_call_original,
    &b_set_fake,
    &b_clear_fake,
    &b_invoke_hook_for_test,
    &b_trigger_tap_for_test,
    &b_resolve_address,
    &b_report_json,
    &b_call_ex,
    &b_state,
    &b_tap_state,
    &b_address,
    &b_tap_address,
    &b_prepare_call,
    &b_note_call_fault,
    &b_wrap,
    &b_wrap_call,
    &b_find_call,
    &b_call_at,
    &b_call_link,
};

}  // namespace

const KilnGateFunctionsApi* GameFunctionsCore::table() noexcept {
    g_bound_core.store(this, std::memory_order_release);
    return &kBoundTable;
}

// This host-private view shares the exact EntryPlan, admission and reclamation machinery
// above. It never binds the global v1 table or treats a community record as a built-in id.
struct CommunitySite::State {
    // Each private core numbers its own v1 subscriptions from one. Those numbers
    // must never authenticate a registration in a different or recreated view.
    // The upper 56 bits reserve a unique block per ticket or original-token
    // range across all sites. The low byte of a ticket is a slot, not authority.
    static constexpr KilnHandle caller_limit = 256;
    static KilnHandle issue(size_t slot = 0) noexcept {
        static std::atomic<KilnHandle> next{caller_limit};
        KilnHandle id = next.load(std::memory_order_relaxed);
        while (id && !next.compare_exchange_weak(id, id + caller_limit, std::memory_order_relaxed)) {}
        return id ? id | slot : 0; // Permanent refusal on wraparound, including nonzero slots.
    }
    static size_t caller_slot(KilnHandle ticket) noexcept { return ticket & (caller_limit - 1); }
    static KilnHandle issue_original() noexcept {
        // Originals are invocation- and thread-bound. Reserve a disjoint range
        // once per 256 originals instead of contending on every callback. A
        // thread that exits abandons the remainder. Never recycle a range.
        static thread_local KilnHandle next = 0;
        if (caller_slot(next) == 0) [[unlikely]] next = issue();
        return next ? next++ : 0;
    }
    struct Pair {
        Lease before, cleanup;
        void (*disabled)(void*);
        bool owned = false;
        std::atomic<bool> open{false};
        Pair(const Handler& a, const Handler& b) : before(a.lease), cleanup(b.lease), disabled(a.disabled) {}
        ~Pair() {
            if (!owned) return;
            if (cleanup.destroy) cleanup.destroy(cleanup.context);
            if (before.destroy) before.destroy(before.context);
        }
        bool enter() {
            if (!open.load(std::memory_order_acquire) || !before.enter(before.context)) return false;
            if (!cleanup.enter(cleanup.context)) {
                before.exit(before.context);
                return false;
            }
            if (open.load(std::memory_order_acquire)) return true;
            exit();
            return false;
        }
        void exit() {
            cleanup.exit(cleanup.context);
            before.exit(before.context);
        }
    };
    struct Subscription {
        KilnHandle ticket;
        KilnOwner owner;
        Observer observer;
        Handler handler;
        std::shared_ptr<Pair> pair;
        Tap tap = nullptr;
    };
    // Never registered in the generated catalog. The stable id is private to this one-row view.
    inline static constexpr functions_schema::FuncDesc observation{
        "fixture.observation", "Community observation", "", "", 1, KILN_GF_SIDE_SERVER,
        KILN_GF_THREAD_SERVER_TICK, KILN_GF_STABILITY_ADVANCED, KILN_GF_MODE_OBSERVE,
        1, 0, KILN_SIG_VOID, 0, false, nullptr, 0
    };
    static functions_schema::FuncDesc direct(Function original, uint32_t modes) {
        static constexpr functions_schema::TapDesc read_only{
            "amount", "", "", KILN_GF_TAP_OBSERVE, true, KILN_GF_REG_RCX | KILN_GF_REG_RDX, 0};
        static constexpr functions_schema::TapDesc checked_edit{
            "amount", "", "", KILN_GF_TAP_MODIFY, true, KILN_GF_REG_RCX | KILN_GF_REG_RDX, KILN_GF_REG_RDX};
        const auto* tap = (modes & edit_amount) ? &checked_edit : (modes & observe_amount) ? &read_only : nullptr;
        constexpr uint32_t options = edit_arguments | observe_amount | edit_amount;
        constexpr uint32_t supported = KILN_GF_MODE_CALL | KILN_GF_MODE_OBSERVE | KILN_GF_MODE_BEFORE |
            KILN_GF_MODE_AFTER | KILN_GF_MODE_CANCEL | KILN_GF_MODE_OVERRIDE | options;
        if (!original || !modes || (modes & ~supported) ||
            ((modes & edit_amount) && !(modes & observe_amount)) ||
            ((modes & (edit_arguments | KILN_GF_MODE_CANCEL)) && !(modes & KILN_GF_MODE_BEFORE)))
            throw std::invalid_argument("unsupported community modes");
        return {"fixture.action", "Community action", "", "", 1, KILN_GF_SIDE_SERVER,
            KILN_GF_THREAD_SERVER_TICK, KILN_GF_STABILITY_ADVANCED, modes & ~options,
            2, 0, KILN_SIG_U32, 4, false, tap, tap ? 1u : 0u};
    }
    struct Caller {
        KilnOwner owner;
        KilnHandle ticket;
        std::atomic<bool> active{true};
        Lease lease{};
        Caller(KilnOwner who, KilnHandle key) : owner(who), ticket(key) {}
        ~Caller() { if (lease.destroy) lease.destroy(lease.context); }
    };
    struct Publication {
        uint64_t generation = 0;
        // Keep the only caller of a single-consumer site in the snapshot
        // itself. Additional callers retain their exact slot, including holes.
        std::shared_ptr<Caller> first;
        bool direct = false;
        std::shared_ptr<const EntryPlan> plan;
        std::shared_ptr<const TapPlan> tap;
        std::vector<std::shared_ptr<Caller>> additional;
        std::vector<uint32_t> pair_before;
        Caller* caller(KilnOwner owner, KilnHandle ticket) const noexcept {
            const auto slot = caller_slot(ticket);
            auto* link = first.get();
            if (slot) {
                if (slot > additional.size()) return nullptr;
                link = additional[slot - 1].get();
            }
            return link && link->ticket == ticket && link->owner == owner ? link : nullptr;
        }
        void index_pairs() {
            for (uint32_t ai = 0; ai < plan->after_n; ++ai) {
                const auto& pair = static_cast<Subscription*>(plan->after_subs()[ai].user)->pair;
                if (!pair) continue;
                if (pair_before.empty()) pair_before.resize(plan->after_n, kNoIndex);
                pair_before[ai] = plan->before_n; // A closing half can never qualify alone.
                for (uint32_t bi = 0; bi < plan->before_n; ++bi) {
                    if (static_cast<Subscription*>(plan->before_subs()[bi].user)->pair != pair) continue;
                    pair_before[ai] = bi;
                    break;
                }
            }
        }
    };
    struct Invocation {
        inline static thread_local Invocation* top = nullptr;
        State* site;
        Invocation* parent;
        // Taps and nested observations must mask any outer original, but
        // only the scalar call dispatcher publishes an active trace here.
        CommunityTrace* trace = nullptr;
        // These stack links are strictly lexical. Neither guard can be copied
        // out of its scope or restore somebody else's link.
        explicit Invocation(State& state) noexcept : site(&state), parent(top) { top = this; }
        Invocation(const Invocation&) = delete;
        Invocation& operator=(const Invocation&) = delete;
        struct ActiveTrace : CommunityTrace {
            Invocation& invocation;
            // GCC 16 diagnoses an escaping stack pointer after inlining these
            // two scoped publications, even though both destructors restore it.
            // Keep the empty bound-call fast path inline on every compiler.
#if defined(__GNUC__) && !defined(__clang__) && __GNUC__ >= 16
            KILN_GF_NOINLINE
#endif
            ActiveTrace(Invocation& scope, const Publication& active) noexcept : invocation(scope) {
                pair_before = active.pair_before.empty() ? nullptr : active.pair_before.data();
                invocation.trace = this;
            }
            ActiveTrace(const ActiveTrace&) = delete;
            ActiveTrace& operator=(const ActiveTrace&) = delete;
            ~ActiveTrace() { invocation.trace = nullptr; }
        };
        ~Invocation() { top = parent; }
        static KILN_GF_NOINLINE void mask(std::optional<Invocation>& nested, State& site) {
            nested.emplace(site);
        }
        static bool contains(State& state) {
            for (auto* p = top; p; p = p->parent) if (p->site == &state) return true;
            return false;
        }
    };
    const functions_schema::FuncDesc descriptor;
    const bool editable = false;
    std::atomic_flag staging = ATOMIC_FLAG_INIT;
    const std::thread::id tick = std::this_thread::get_id();
    void* context;
    Action action = nullptr;
    Function function = nullptr;
    Fault fault;
    Account account;
    GameFunctionsCore core;
    std::mutex writer;
    std::vector<std::shared_ptr<Caller>> callers;
    std::shared_ptr<const Publication> published;
    std::atomic<const Publication*> admission{nullptr};

    const Publication* capture(ebr::ReadGuard& guard, std::shared_ptr<const Publication>& pin) {
        if (guard.active()) [[likely]] return admission.load(ebr::kGuardedLoad);
        std::lock_guard lock(writer);
        pin = published;
        return pin.get();
    }

    // Keep the full register frame, cleanup bitsets and exception state off
    // the empty call's stack. Timed calls still need the original's clock pause.
    KILN_GF_NOINLINE Result call_plan(const Publication& view, ebr::ReadGuard& guard, Invocation& current, Input input) {
        KilnCallFrame frame{};
        frame.gpr[0] = input.item;
        frame.gpr[1] = input.amount;
        Invocation::ActiveTrace trace(current, view);
        auto& engine = *core.impl_;
        const auto result = engine.dispatch_entry_with_plan<State>(0, engine.hot_funcs[0], view.plan.get(), nullptr,
            guard, &frame, 0, OrigMode::LiveHook, 0, false, 0, &trace);
        if (result != KILN_OK) return {Status::Interrupted, 0, view.generation};
        return {trace.cancelled ? Status::Cancelled : Status::Ok, static_cast<uint32_t>(frame.rax), view.generation};
    }
    KILN_GF_ALWAYS_INLINE Result call_on(const Publication& view, ebr::ReadGuard& guard, KilnOwner owner,
                                        KilnHandle ticket, Input input, void* ctx, Capture after_capture) {
        if (after_capture) after_capture(ctx);
        Invocation current(*this);
        auto* link = view.caller(owner, ticket);
        if (!link || !link->active.load(std::memory_order_acquire)) return {Status::Closed};
        if (!link->lease.enter(link->lease.context)) return {Status::Denied};
        struct Exit {
            const Lease& lease;
            ~Exit() { lease.exit(lease.context); }
        } exit{link->lease};
        if (!link->active.load(std::memory_order_acquire)) return {Status::Closed};
        const auto result = view.direct
            ? Result{Status::Ok, GameFunctionsCore::Impl::dispatch_empty(guard, [&] { return function(context, input); }),
                     view.generation}
            : call_plan(view, guard, current, input);
        if (!link->active.load(std::memory_order_acquire)) return {Status::Interrupted, 0, view.generation};
        return result;
    }

    struct CallbackFault {};
    static bool valid(Input input) { return input.item && input.amount && input.amount <= 1000000; }
    static bool admit_override(void* ctx) noexcept {
        const auto& lease = static_cast<Subscription*>(ctx)->handler.lease;
        return lease.enter(lease.context);
    }
    static bool notify(uint32_t value, const void* user) noexcept {
        const auto& observer = static_cast<const Subscription*>(user)->observer;
        try { return observer.notify(observer.context, value) == 1; }
        catch (...) { return false; }
    }
    static void KILN_CALL observe(KilnGameFuncCall* call, void* user) {
        if (!notify(static_cast<uint32_t>(call->frame->gpr[0]), user)) throw CallbackFault{};
    }
    template<uint32_t phase>
    static KILN_GF_ALWAYS_INLINE void KILN_CALL invoke(KilnGameFuncCall* call, void* user) {
        const auto& link = *static_cast<const Subscription*>(user);
        auto& frame = *call->frame;
        Input input{static_cast<uint32_t>(frame.gpr[0]), static_cast<uint32_t>(frame.gpr[1])};
        const auto& handler = link.handler;
        const auto& lease = handler.lease;
        // The latest eligible override has already acquired its lease in the
        // winner walk. A held replacement must not shadow an earlier live one.
        auto& current = *Invocation::top->trace;
        if constexpr (phase != KILN_GF_PHASE_OVERRIDE) {
            if (link.pair) {
                if constexpr (phase == KILN_GF_PHASE_BEFORE) {
                    if (!link.pair->enter()) { current.skipped = true; return; }
                    current.entered[current.before / 64] |= uint64_t{1} << (current.before % 64);
                }
            } else if (!lease.enter(lease.context)) {
                current.skipped = true;
                return;
            }
        }
        struct Exit {
            const Subscription& link;
            ~Exit() {
                if (link.pair) {
                    if constexpr (phase == KILN_GF_PHASE_AFTER) link.pair->exit();
                } else link.handler.lease.exit(link.handler.lease.context);
            }
        } exit{link};
        if constexpr (phase == KILN_GF_PHASE_OVERRIDE) {
            current.original = issue_original();
            if (!current.original) throw CallbackFault{};
            current.winner = link.owner;
            current.call = call;
            struct Expire {
                CommunityTrace& current;
                ~Expire() { current.original = 0; current.call = nullptr; current.winner = 0; }
            } expire{current};
            uint32_t value{};
            if (handler.replace(lease.context, input, current.original, &value) != 1) throw CallbackFault{};
            frame.rax = value;
        } else if constexpr (phase == KILN_GF_PHASE_BEFORE) {
            Edit proposed{input, 0, 0};
            if (handler.before(lease.context, &proposed) != 1 || !valid(proposed.input) ||
                (!(handler.rights & edit_arguments) && (proposed.input.item != input.item || proposed.input.amount != input.amount)) ||
                proposed.cancel > 1 || (proposed.cancel && !(handler.rights & KILN_GF_MODE_CANCEL)) ||
                (!proposed.cancel && proposed.value != 0)) throw CallbackFault{};
            // Commit both arguments together. No callback can retain the frame or set flags directly.
            frame.gpr[0] = proposed.input.item;
            frame.gpr[1] = proposed.input.amount;
            if (proposed.cancel) {
                call->flags |= KILN_GF_CALL_CANCELLED;
                frame.rax = proposed.value;
                current.cancelled = true;
            }
        } else {
            const Outcome outcome{input, call->flags, call->flags & KILN_GF_CALL_UNWINDING ? 0u : static_cast<uint32_t>(frame.rax)};
            if (handler.finish(lease.context, &outcome) != 1) throw CallbackFault{};
        }
    }
    static bool visit_copy(void* user, Input input, uint32_t& proposed) noexcept {
        const auto& link = *static_cast<const Subscription*>(user);
        const auto& lease = link.handler.lease;
        if (!lease.enter(lease.context)) return true;
        struct Exit {
            const Lease& lease;
            ~Exit() { lease.exit(lease.context); }
        } exit{lease};
        const bool edit = link.handler.rights == edit_amount;
        try {
            return link.tap(lease.context, input, edit ? &proposed : nullptr) == 1 && valid({input.item, proposed});
        } catch (...) { return false; }
    }
    static void KILN_CALL visit(KilnRegisters* sample, uintptr_t, void* user) {
        auto amount = static_cast<uint32_t>(sample->rdx);
        if (!visit_copy(user, {static_cast<uint32_t>(sample->rcx), amount}, amount)) throw CallbackFault{};
        if (static_cast<const Subscription*>(user)->handler.rights == edit_amount) sample->rdx = amount;
    }
    static void KILN_CALL destroy(void* user) {
        std::unique_ptr<Subscription> sub(static_cast<Subscription*>(user));
        if (sub->pair) return;
        const auto& observer = sub->observer;
        if (observer.destroy) observer.destroy(observer.context);
        const auto& lease = sub->handler.lease;
        if (lease.destroy) lease.destroy(lease.context);
    }
    static void KILN_CALL disabled(KilnHandle, void* user) {
        const auto& link = *static_cast<const Subscription*>(user);
        if (link.pair) {
            if (link.pair->open.exchange(false, std::memory_order_acq_rel) && link.pair->disabled)
                link.pair->disabled(link.pair->before.context);
            return;
        }
        const auto& observer = link.observer;
        if (observer.disabled) observer.disabled(observer.context);
        const auto& handler = link.handler;
        if (handler.disabled) handler.disabled(handler.lease.context);
    }
    static KilnResult forward(void* ctx, KilnCallFrame* frame) {
        auto& s = *static_cast<State*>(ctx);
        if (s.function)
            frame->rax = s.function(s.context, {static_cast<uint32_t>(frame->gpr[0]), static_cast<uint32_t>(frame->gpr[1])});
        else if (s.action) s.action(s.context, static_cast<uint32_t>(frame->gpr[0]));
        return KILN_OK;
    }
    static bool guarded(void*, KilnGameFuncFn fn, KilnGameFuncCall* call, void* user, volatile const bool*) {
        // Consume the reverse callback's checked result without converting
        // a reported managed fault into a C++ exception.
        try {
            if (fn == observe) return notify(static_cast<uint32_t>(call->frame->gpr[0]), user);
            fn(call, user);
            return true;
        } catch (...) { return false; }
    }
    static bool guarded_tap(void*, KilnGameTapFn fn, KilnRegisters* sample, uintptr_t caller, void* user) {
        try { fn(sample, caller, user); return true; }
        catch (...) { return false; }
    }
    struct Clock {
        static uint64_t now() noexcept {
            using namespace std::chrono;
            return static_cast<uint64_t>(duration_cast<nanoseconds>(steady_clock::now().time_since_epoch()).count());
        }
    };
    // The phase was checked at registration. Dispatch its exact adapter
    // without a second walk through the other handler shapes. The optional
    // clock and the exception boundary cover the entire lease as before.
    template<uint32_t phase>
    static KILN_GF_ALWAYS_INLINE bool checked_handler(const HotSub& sub, KilnGameFuncCall& call) noexcept {
        if (sub.fn != invoke<phase>) return false;
        if (sub.account) [[unlikely]] {
            hooks::timing::Scope<Clock> timer(static_cast<hooks::timing::Counter*>(sub.account));
            return guarded(nullptr, sub.fn, &call, sub.user, nullptr);
        }
        try { invoke<phase>(&call, sub.user); return true; }
        catch (...) { return false; }
    }
    GameFunctionsEnv environment() {
        GameFunctionsEnv env{};
        env.ctx = this;
        env.owner_access = [](void*, KilnOwner owner) { return OwnerAccess{owner != 0, true}; };
        env.call_original_frame = forward;
        env.guarded_invoke_sub = guarded;
        env.guarded_invoke_tap = guarded_tap;
        if (account) {
            env.subscriber_account = [](void* ctx, KilnHandle, std::string_view owner, std::string_view label) -> void* {
                auto& s = *static_cast<State*>(ctx);
                return s.account(s.context, owner, label);
            };
            env.timed_invoke_sub = [](void* ctx, void* counter, KilnGameFuncFn fn, KilnGameFuncCall* call,
                                      void* user, volatile const bool* in_original) {
                hooks::timing::Scope<Clock> timer(static_cast<hooks::timing::Counter*>(counter));
                return guarded(ctx, fn, call, user, in_original);
            };
            env.timed_invoke_tap = [](void* ctx, void* counter, KilnGameTapFn fn, KilnRegisters* sample,
                                      uintptr_t caller, void* user) {
                hooks::timing::Scope<Clock> timer(static_cast<hooks::timing::Counter*>(counter));
                return guarded_tap(ctx, fn, sample, caller, user);
            };
            env.call_original_frame = [](void* ctx, KilnCallFrame* frame) {
                hooks::timing::Pause<Clock> pause; // exclude the original from an override's own time
                return forward(ctx, frame);
            };
        }
        env.report_fault = [](void* ctx, const GameFunctionFault& detail) {
            auto& s = *static_cast<State*>(ctx);
            {
                std::lock_guard lock(s.writer);
                for (const auto& link : s.callers)
                    if (link && link->owner == detail.owner) link->active.store(false, std::memory_order_release);
            }
            // Reporting is advisory. An exception here would skip the pending
            // disable notifications and could strand an entered pair before
            // the dispatcher reaches its cleanup guard.
            if (s.fault) {
                try { s.fault(s.context, detail.owner, detail.also_disabled); }
                catch (...) {}
            }
        };
        return env;
    }
    State(void* ctx, Action original, Fault report, Account lookup)
        : descriptor(observation), context(ctx), action(original), fault(report), account(lookup),
          core(environment(), &descriptor, 1) {}
    State(void* ctx, Function original, Fault report, uint32_t modes, Account lookup)
        : descriptor(direct(original, modes)), editable((modes & edit_arguments) != 0), context(ctx), function(original),
          fault(report), account(lookup), core(environment(), &descriptor, 1) {}
};

CommunitySite::CommunitySite(void* context, Action original, Fault fault, Account account)
    : state_(std::make_unique<State>(context, original, fault, account)) {
    publish(); // permanent inert forwarding view
}
CommunitySite::CommunitySite(void* context, Function original, Fault fault, uint32_t modes, Account account)
    : state_(std::make_unique<State>(context, original, fault, modes, account)) {
    publish();
}
CommunitySite::~CommunitySite() = default;

KilnHandle CommunitySite::stage(KilnOwner owner, int32_t priority, Observer observer) {
    if (!owner || !observer.notify) return 0;
    return stage_entry(owner, priority, KILN_GF_PHASE_OBSERVE, observer, {});
}

KilnHandle CommunitySite::stage_handler(KilnOwner owner, int32_t priority, Handler handler) {
    if (!owner || !state_->function || !handler.lease.enter || !handler.lease.exit) return 0;
    uint32_t phase;
    if (handler.replace) {
        if (handler.before || handler.finish || handler.rights != KILN_GF_MODE_OVERRIDE) return 0;
        phase = KILN_GF_PHASE_OVERRIDE;
    } else if (handler.before && !handler.finish && (handler.rights & KILN_GF_MODE_BEFORE)) {
        if (handler.rights & ~(KILN_GF_MODE_BEFORE | KILN_GF_MODE_CANCEL | edit_arguments)) return 0;
        phase = KILN_GF_PHASE_BEFORE;
    } else if (handler.finish && !handler.before &&
               (handler.rights == KILN_GF_MODE_AFTER || handler.rights == KILN_GF_MODE_OBSERVE)) {
        phase = handler.rights == KILN_GF_MODE_AFTER ? KILN_GF_PHASE_AFTER : KILN_GF_PHASE_OBSERVE;
    } else return 0;
    const auto allowed = state_->descriptor.modes | (state_->editable ? edit_arguments : 0u);
    if (handler.rights & ~allowed) return 0;
    return stage_entry(owner, priority, phase, {}, handler);
}

KilnHandle CommunitySite::stage_pair(KilnOwner owner, int32_t priority, Handler before, Handler cleanup) {
    const auto allowed = state_->descriptor.modes | (state_->editable ? edit_arguments : 0u);
    if (!owner || !state_->function || !before.before || before.replace || before.finish ||
        !before.lease.enter || !before.lease.exit || !cleanup.lease.enter || !cleanup.lease.exit ||
        cleanup.before || cleanup.replace || !cleanup.finish || cleanup.disabled ||
        cleanup.rights != KILN_GF_MODE_AFTER || !(before.rights & KILN_GF_MODE_BEFORE) ||
        (before.rights & ~(KILN_GF_MODE_BEFORE | KILN_GF_MODE_CANCEL | edit_arguments)) ||
        ((before.rights | cleanup.rights) & ~allowed)) return 0;
    return stage_entry(owner, priority, KILN_GF_PHASE_BEFORE, {}, before, &cleanup);
}

KilnHandle CommunitySite::stage_entry(KilnOwner owner, int32_t priority, uint32_t phase, Observer observer,
                                      Handler handler, const Handler* cleanup) {
    if (state_->staging.test_and_set(std::memory_order_acquire)) return 0;
    struct Reset {
        std::atomic_flag& busy;
        ~Reset() { busy.clear(std::memory_order_release); }
    } reset{state_->staging};
    if (phase == KILN_GF_PHASE_BEFORE) {
        auto& engine = *state_->core.impl_;
        std::lock_guard lock(engine.mu);
        if (engine.cold_funcs[0].plan->before_n >= before_limit) return 0;
    }
    const auto ticket = State::issue();
    if (!ticket) return 0;
    auto pair = cleanup ? std::make_shared<State::Pair>(handler, *cleanup) : nullptr;
    auto copy = std::make_unique<State::Subscription>(State::Subscription{ticket, owner, observer, handler, pair});
    KilnGameFuncSubDesc spec{};
    spec.size = sizeof(spec);
    spec.func_id = state_->descriptor.stable_id;
    spec.phase = phase;
    spec.flags = KILN_GF_SUB_ADVANCED_MOD | KILN_GF_SUB_CHECKED;
    spec.priority = priority;
    spec.destroy_user = State::destroy;
    spec.on_disabled = State::disabled;
    KilnHandle local = 0;
    // Scalar observers share the read-only outcome adapter with after handlers.
    const auto callback = observer.notify ? State::observe :
        handler.before ? State::invoke<KILN_GF_PHASE_BEFORE> :
        handler.replace ? State::invoke<KILN_GF_PHASE_OVERRIDE> : State::invoke<KILN_GF_PHASE_AFTER>;
    if (state_->core.subscribe(owner, &spec, callback, copy.get(), &local) != KILN_OK) return 0;
    copy.release();
    if (cleanup) {
        // No publication can capture the half-built pair. Both contexts remain
        // owned by the submitter on rollback, including concurrent owner fault.
        KilnHandle after = 0;
        try {
            auto other = std::make_unique<State::Subscription>(State::Subscription{ticket, owner, {}, *cleanup, pair});
            spec.phase = KILN_GF_PHASE_AFTER;
            if (state_->core.subscribe(owner, &spec, State::invoke<KILN_GF_PHASE_AFTER>, other.get(), &after) == KILN_OK) {
                other.release();
                auto& engine = *state_->core.impl_;
                std::lock_guard lock(engine.mu);
                if (engine.handles.contains(local) && engine.handles.contains(after)) {
                    pair->owned = true;
                    pair->open.store(true, std::memory_order_release);
                    return ticket;
                }
            }
        } catch (...) {
            state_->core.unsubscribe(local);
            if (after) state_->core.unsubscribe(after);
            throw;
        }
        state_->core.unsubscribe(local);
        if (after) state_->core.unsubscribe(after);
        return 0;
    }
    return ticket;
}

KilnHandle CommunitySite::stage_tap(KilnOwner owner, int32_t priority, Lease lease, Tap visit, bool edit,
                                    void (*disabled)(void*)) {
    if (!owner || !lease.enter || !lease.exit || !visit || !state_->descriptor.tap_count ||
        (edit && state_->descriptor.taps->mode != KILN_GF_TAP_MODIFY)) return 0;
    const auto ticket = State::issue();
    if (!ticket) return 0;
    Handler handler{lease, disabled, nullptr, nullptr, edit ? edit_amount : observe_amount};
    auto copy = std::make_unique<State::Subscription>(State::Subscription{ticket, owner, {}, handler, {}, visit});
    KilnGameFuncTapDesc spec{};
    spec.size = sizeof(spec);
    spec.func_id = state_->descriptor.stable_id;
    spec.mode = edit ? KILN_GF_TAP_MODIFY : KILN_GF_TAP_OBSERVE;
    spec.flags = KILN_GF_SUB_ADVANCED_MOD | KILN_GF_SUB_CHECKED;
    spec.priority = priority;
    spec.destroy_user = State::destroy;
    spec.on_disabled = State::disabled;
    KilnHandle local = 0;
    if (state_->core.subscribe_tap(owner, &spec, State::visit, copy.get(), &local) != KILN_OK) return 0;
    copy.release();
    return ticket;
}

KilnHandle CommunitySite::stage_call(KilnOwner owner, Lease lease) {
    if (!owner || !lease.enter || !lease.exit || !(state_->descriptor.modes & KILN_GF_MODE_CALL)) return 0;
    std::lock_guard lock(state_->writer);
    auto& list = state_->callers;
    size_t slot = 0;
    while (slot < list.size() && list[slot]) ++slot;
    if (slot >= State::caller_limit) return 0;
    const auto ticket = State::issue(slot);
    if (!ticket) return 0;
    auto link = std::make_shared<State::Caller>(owner, ticket);
    if (slot == list.size()) list.push_back(link);
    else list[slot] = link;
    link->lease = lease;
    return ticket;
}

bool CommunitySite::close(KilnOwner owner, KilnHandle ticket) {
    if (!owner || !ticket) return false;
    std::shared_ptr<State::Caller> retired;
    {
        std::lock_guard lock(state_->writer);
        auto& list = state_->callers;
        const auto slot = State::caller_slot(ticket);
        if (slot < list.size() && list[slot] && list[slot]->owner == owner && list[slot]->ticket == ticket) {
            retired = std::move(list[slot]);
            retired->active.store(false, std::memory_order_release);
            while (!list.empty() && !list.back()) list.pop_back();
            return true;
        }
    }
    auto& engine = *state_->core.impl_;
    KilnHandle local = 0, second = 0;
    {
        std::lock_guard l(engine.mu);
        const auto& subs = engine.cold_funcs[0].subs;
        for (const auto& sub : subs) {
            const auto& link = *static_cast<const State::Subscription*>(sub->user);
            if (sub->owner != owner || link.ticket != ticket) continue;
            if (link.pair) link.pair->open.store(false, std::memory_order_release);
            if (!local) local = sub->handle;
            else second = sub->handle;
        }
        if (!local && state_->descriptor.tap_count) {
            for (const auto& sub : engine.cold_taps[0].subs)
                if (sub->owner == owner && static_cast<State::Subscription*>(sub->user)->ticket == ticket)
                    local = sub->handle;
        }
    }
    // Core tickets never rebind. The last reference can run the user destructor outside mu.
    const bool removed = local && state_->core.unsubscribe(local) == KILN_OK;
    if (second) state_->core.unsubscribe(second);
    return removed;
}

uint64_t CommunitySite::publish() {
    auto next = std::make_shared<State::Publication>();
    auto& s = *state_;
    auto& engine = *s.core.impl_;
    std::shared_ptr<const State::Publication> prior;
    {
        std::lock_guard lock(s.writer);
        std::lock_guard l(engine.mu);
        if (s.staging.test(std::memory_order_acquire)) return 0;
        next->plan = engine.cold_funcs[0].plan;
        next->direct = !s.account && next->plan->kind == PlanKind::Empty;
        if (s.descriptor.tap_count) next->tap = engine.cold_taps[0].plan;
        next->index_pairs();
        if (!s.callers.empty()) {
            next->first = s.callers.front();
            next->additional.assign(s.callers.begin() + 1, s.callers.end());
        }
        next->generation = s.published ? s.published->generation + 1 : 1;
        prior = std::move(s.published);
        s.published = next;
        s.admission.store(next.get(), std::memory_order_seq_cst);
    }
    ebr::retire(std::move(prior));
    return next->generation;
}

bool CommunitySite::ready(KilnOwner owner, KilnHandle ticket) const {
    std::lock_guard lock(state_->writer);
    if (const auto* link = state_->published->caller(owner, ticket)) return link->active.load(std::memory_order_acquire);
    if (state_->published->tap) {
        for (const auto& sub : state_->published->tap->keep)
            if (sub->owner == owner && static_cast<State::Subscription*>(sub->user)->ticket == ticket)
                return sub->active.load(std::memory_order_acquire);
    }
    for (const auto& sub : state_->published->plan->keep) {
        const auto& link = *static_cast<const State::Subscription*>(sub->user);
        if (sub->owner == owner && link.ticket == ticket)
            return (!link.pair || link.pair->open.load(std::memory_order_acquire))
                && sub->active.load(std::memory_order_acquire);
    }
    return false;
}

uint64_t CommunitySite::dispatch(uint32_t value, bool no_slot, void* context, Capture after_capture) {
    auto& s = *state_;
    if (s.function) return 0; // Only checked calls may enter a two-argument action.
    // The single-value descriptor cannot install handlers or direct callers.
    // A nested notification still needs an Invocation to mask any outer
    // original token for the duration of its callbacks.
    ebr::ReadGuard guard = no_slot ? ebr::ReadGuard(nullptr) : ebr::ReadGuard();
    std::shared_ptr<const State::Publication> pin;
    const auto* captured = s.capture(guard, pin);
    if (after_capture) after_capture(context);
    std::optional<State::Invocation> nested;
    if (State::Invocation::top) [[unlikely]] State::Invocation::mask(nested, s);
    auto& engine = *s.core.impl_;
    if (captured->direct) {
        return engine.dispatch_empty(guard, [&] {
            if (s.action) s.action(s.context, value);
            return captured->generation;
        });
    }
    KilnCallFrame frame{};
    frame.gpr[0] = value;
    engine.dispatch_entry_with_plan<State>(0, engine.hot_funcs[0], captured->plan.get(), nullptr,
        guard, &frame, 0, OrigMode::LiveHook, 0, false, 0);
    return captured->generation;
}

CommunitySite::Result CommunitySite::original(KilnOwner owner, KilnHandle token) noexcept {
    auto* scope = State::Invocation::top;
    if (!scope || !token || scope->site != state_.get()) return {Status::Closed};
    auto* current = scope->trace;
    if (!current || current->winner != owner ||
        current->original != token || !current->call) return {Status::Closed};
    current->original = 0; // Consume before transferring control, even when the action throws.
    try {
        if (state_->core.call_original(current->call) != KILN_OK) return {Status::Interrupted};
        return {Status::Ok, static_cast<uint32_t>(current->call->frame->rax)};
    } catch (...) {
        // Defer until we have left the reverse callback and processed its own status.
        current->unwind = std::current_exception();
        return {Status::Interrupted};
    }
}

CommunitySite::Result CommunitySite::sample(Input input, bool no_slot, void* context, Capture after_capture) {
    auto& s = *state_;
    if (!s.descriptor.tap_count) return {Status::Unsupported};
    if (!State::valid(input)) return {Status::Invalid};
    if (s.tick != std::this_thread::get_id()) return {Status::WrongThread};
    if (State::Invocation::contains(s)) return {Status::Recursive};
    ebr::ReadGuard guard = no_slot ? ebr::ReadGuard(nullptr) : ebr::ReadGuard();
    std::shared_ptr<const State::Publication> pin;
    const auto* captured = s.capture(guard, pin);
    if (after_capture) after_capture(context);
    State::Invocation current(s);
    KilnRegisters sample{};
    sample.rcx = input.item;
    sample.rdx = input.amount;
    auto& engine = *s.core.impl_;
    engine.dispatch_tap_with_plan<State>(engine.hot_taps[0], 0, captured->tap.get(), &sample, 0);
    return {Status::Ok, static_cast<uint32_t>(sample.rdx), captured->generation};
}

CommunitySite::Result CommunitySite::call(KilnOwner owner, KilnHandle ticket, Input input, bool no_slot,
                                          void* context, Capture after_capture) {
    auto& s = *state_;
    if (!(s.descriptor.modes & KILN_GF_MODE_CALL)) return {Status::Unsupported};
    if (!owner || !ticket || !State::valid(input)) return {Status::Invalid};
    if (s.tick != std::this_thread::get_id()) return {Status::WrongThread};
    if (State::Invocation::contains(s)) return {Status::Recursive};
    ebr::ReadGuard guard = no_slot ? ebr::ReadGuard(nullptr) : ebr::ReadGuard();
    if (guard.active()) [[likely]]
        return s.call_on(*s.admission.load(ebr::kGuardedLoad), guard, owner, ticket, input, context, after_capture);
    std::shared_ptr<const State::Publication> pin;
    return s.call_on(*s.capture(guard, pin), guard, owner, ticket, input, context, after_capture);
}

}  // namespace kiln::gate
